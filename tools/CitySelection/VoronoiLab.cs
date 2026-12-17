using System.Text;
using System.Globalization;
using System.IO.Compression;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Triangulate;

static partial class VoronoiLab
{
    sealed record Pt(double X, double Y);

    static readonly GeometryFactory GeometryFactory =
        NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326);

    // Geographic territory and diplomatic owner are deliberately separate.
    // These overseas territories keep their own geometry/city selection but
    // belong to France for ownership, diplomacy and war.
    static readonly HashSet<string> FrenchOwnedTerritories =
        new(StringComparer.OrdinalIgnoreCase) { "GF", "GP", "MQ", "RE", "YT" };

    static string OwnerCode(string territoryCode) =>
        FrenchOwnedTerritories.Contains(territoryCode) ? "FR" : territoryCode;

    // World Conquest political model: Crimea is an independent starting territory.
    const string CrimeaTerritoryCode = "XC";
    static readonly HashSet<long> CrimeaCityIds = new()
    {
        694423,  // Sevastopol
        706524,  // Kerch
        692315,  // Sudak
        693805,  // Simferopol
        688105   // Yevpatoriya
    };

    static readonly HashSet<long> MissingIslandCityIds = new()
    {
        400747,    // Abū Mūsá
        7552914,   // Nangan
        13535608,  // Bạch Long Vĩ
        13512695   // Thổ Châu
    };

    static string TerritoryCode(City city) =>
        CrimeaCityIds.Contains(city.Id) ? CrimeaTerritoryCode : city.Country;

    static readonly Dictionary<string, string[]> TerritoryNameAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["GF"] = new[] { "French Guiana", "Guyane française", "Guyane" },
            ["GP"] = new[] { "Guadeloupe" },
            ["MQ"] = new[] { "Martinique" },
            ["RE"] = new[] { "Réunion", "Reunion" },
            ["YT"] = new[] { "Mayotte" },
            ["TW"] = new[] { "Taiwan" },
            ["XK"] = new[] { "Kosovo" }
        };

    // Build the same territory-local planar Voronoi cells as the production
    // experiment, but use NTS's Delaunay-backed builder instead of clipping
    // every site against every other site (quadratic in the number of cities).
    // The returned polygons are uncut by territory borders; callers clip each
    // one against the newly reconstructed mask.
    public static Dictionary<long, Geometry> BuildRawWorldCells(
        IReadOnlyDictionary<string, List<City>> selected,
        IReadOnlyDictionary<string, Geometry> territoryMasks)
    {
        var cities = selected.OrderBy(item => item.Key, StringComparer.Ordinal)
            .SelectMany(item => item.Value.OrderBy(city => city.Id)).ToArray();
        if (cities.Length == 0) return new Dictionary<long, Geometry>();
        var referenceLat = cities.Average(city => city.Lat) * Math.PI / 180.0;
        var cosLat = Math.Cos(referenceLat);
        var output = new Dictionary<long, Geometry>(cities.Length);

        foreach (var (territoryCode, territoryCities) in selected.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (!territoryMasks.TryGetValue(territoryCode, out var territory))
                throw new InvalidOperationException($"Missing reconstructed territory mask for {territoryCode}.");
            var orderedCities = territoryCities.OrderBy(city => city.Id).ToArray();
            var sites = new List<Coordinate>(orderedCities.Length);
            var idBySite = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var city in orderedCities)
            {
                var site = new Coordinate(city.Lon * cosLat, city.Lat);
                var key = SiteKey(site);
                if (!idBySite.TryAdd(key, city.Id))
                    throw new InvalidOperationException($"Two selected cities in territory {territoryCode} share the same Voronoi site {key}.");
                sites.Add(site);
            }
            var envelope = territory.EnvelopeInternal;
            var minX = envelope.MinX * cosLat - .5;
            var maxX = envelope.MaxX * cosLat + .5;
            var minY = envelope.MinY - .5;
            var maxY = envelope.MaxY + .5;

            if (orderedCities.Length == 1)
            {
                var rectangle = GeometryFactory.CreatePolygon(new[]
                {
                    new Coordinate(minX, minY), new Coordinate(maxX, minY),
                    new Coordinate(maxX, maxY), new Coordinate(minX, maxY),
                    new Coordinate(minX, minY)
                });
                output[orderedCities[0].Id] = AffineTransformation.ScaleInstance(1.0 / cosLat, 1.0).Transform(rectangle);
                continue;
            }

            var builder = new VoronoiDiagramBuilder
            {
                ClipEnvelope = new Envelope(minX, maxX, minY, maxY),
                Tolerance = 0.0
            };
            builder.SetSites(sites);
            var diagram = builder.GetDiagram(GeometryFactory);
            for (var i = 0; i < diagram.NumGeometries; i++)
            {
                var face = diagram.GetGeometryN(i);
                if (face.UserData is not Coordinate site || !idBySite.TryGetValue(SiteKey(site), out var id))
                    throw new InvalidOperationException($"Voronoi builder returned an unrecognized site in territory {territoryCode}.");
                Geometry rawCell = AffineTransformation.ScaleInstance(1.0 / cosLat, 1.0).Transform(face);
                if (!rawCell.IsValid) rawCell = rawCell.Buffer(0);
                output[id] = rawCell;
            }
            if (orderedCities.Any(city => !output.ContainsKey(city.Id)))
                throw new InvalidOperationException($"Voronoi builder returned {diagram.NumGeometries} cells for {orderedCities.Length} cities in territory {territoryCode}.");
        }
        return output;
    }

    static string SiteKey(Coordinate site) => $"{Math.Round(site.X, 9):F9}|{Math.Round(site.Y, 9):F9}";

    public static async Task GenerateWorldAsync(
        HttpClient http,
        string outDir,
        IReadOnlyDictionary<string, List<City>> worldSelection,
        double populationWeight = .60)
    {
        var sourceCities = worldSelection.Values.SelectMany(x => x).ToList();
        var countryTerritories = await LoadCountryTerritoriesAsync(
            http,
            sourceCities.Select(TerritoryCode).Distinct(StringComparer.OrdinalIgnoreCase));

        // GeoNames assigns the Moroccan country code to some seeds located inside
        // the World Conquest EH override. Classify those seeds against the same
        // reconstructed geometry that will clip their Voronoi cells.
        var westernSaharaCityIds = sourceCities
            .Where(city => string.Equals(city.Country, "MA", StringComparison.OrdinalIgnoreCase))
            .Where(city => countryTerritories["EH"].Covers(
                GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat))))
            .Select(city => city.Id)
            .ToHashSet();

        string AssignedTerritoryCode(City city) =>
            westernSaharaCityIds.Contains(city.Id) ? "EH" : TerritoryCode(city);

        var selected = sourceCities
            .GroupBy(AssignedTerritoryCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var quotas = selected.ToDictionary(x => x.Key, x => x.Value.Count, StringComparer.OrdinalIgnoreCase);
        var cities = selected.Values.SelectMany(x => x).ToList();

        Console.WriteLine($"Worldwide Voronoi input: {cities.Count:N0} selected cities in {selected.Count} territories.");

        var referenceLat = cities.Average(c => c.Lat) * Math.PI / 180.0;
        var cosLat = Math.Cos(referenceLat);

        // Canonical initial territories: each country's cities partition only that
        // country's current Natural Earth 10m territory. This guarantees that at T0
        // the union of a country's cells reconstructs its present-day border/coastline.
        await ApplyMissingIslandPatchesAsync(http, countryTerritories, cities, AssignedTerritoryCode);
        var clippedCells = Enumerable.Repeat<Geometry>(GeometryFactory.CreatePolygon(), cities.Count).ToList();
        var voronoiCandidates = new HashSet<(int A, int B)>();

        var globalIndexById = cities
            .Select((city, index) => (city.Id, index))
            .ToDictionary(x => x.Id, x => x.index);

        foreach (var (countryCode, countryCities) in selected)
        {
            if (!countryTerritories.TryGetValue(countryCode, out var countryGeometry))
                throw new InvalidOperationException($"Missing Natural Earth territory for {countryCode}.");

            var countryPts = countryCities
                .Select(city => new Pt(city.Lon * cosLat, city.Lat))
                .ToList();

            var env = countryGeometry.EnvelopeInternal;
            var minX = env.MinX * cosLat - .5;
            var maxX = env.MaxX * cosLat + .5;
            var minY = env.MinY - .5;
            var maxY = env.MaxY + .5;

            for (var localIndex = 0; localIndex < countryCities.Count; localIndex++)
            {
                var poly = new List<Pt>
                {
                    new(minX, minY), new(maxX, minY),
                    new(maxX, maxY), new(minX, maxY)
                };

                for (var j = 0; j < countryPts.Count && poly.Count > 0; j++)
                {
                    if (localIndex == j) continue;
                    poly = ClipCloserTo(poly, countryPts[localIndex], countryPts[j]);
                }

                // Record mathematical Voronoi neighbours before any country clipping.
                // This is much more reliable than trying to rediscover adjacency from
                // separately clipped polygons afterwards.
                for (var j = 0; j < countryPts.Count; j++)
                {
                    if (localIndex == j) continue;
                    if (!SharesVoronoiEdge(poly, countryPts[localIndex], countryPts[j])) continue;

                    var aGlobal = globalIndexById[countryCities[localIndex].Id];
                    var bGlobal = globalIndexById[countryCities[j].Id];
                    voronoiCandidates.Add((Math.Min(aGlobal, bGlobal), Math.Max(aGlobal, bGlobal)));
                }

                var rawCell = ToPolygon(poly, cosLat);
                Geometry clipped;
                try
                {
                    clipped = rawCell.Intersection(countryGeometry);
                }
                catch
                {
                    clipped = rawCell.Buffer(0).Intersection(countryGeometry.Buffer(0));
                }

                if (!clipped.IsValid) clipped = clipped.Buffer(0);
                clippedCells[globalIndexById[countryCities[localIndex].Id]] = clipped;
            }
        }

        // Validate same-country mathematical neighbours against the clipped
        // geometries, then discover cross-border contacts separately.
        var adjacency = new HashSet<(int A, int B)>();

        foreach (var pair in voronoiCandidates)
        {
            if (ShareBoundarySegment(clippedCells[pair.A], clippedCells[pair.B]))
                adjacency.Add(pair);
        }

        // Cross-border adjacency: only compare cells from countries whose
        // Natural Earth envelopes touch. This avoids an O(n²) world scan.
        var indicesByCountry = cities
            .Select((city, index) => (Country: AssignedTerritoryCode(city), index))
            .GroupBy(x => x.Country, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.index).ToArray(), StringComparer.OrdinalIgnoreCase);
        var countryCodes = selected.Keys.ToArray();

        for (var ci = 0; ci < countryCodes.Length; ci++)
        {
            var codeA = countryCodes[ci];
            var envA = new Envelope(countryTerritories[codeA].EnvelopeInternal);
            envA.ExpandBy(1e-4);

            for (var cj = ci + 1; cj < countryCodes.Length; cj++)
            {
                var codeB = countryCodes[cj];
                if (!envA.Intersects(countryTerritories[codeB].EnvelopeInternal)) continue;

                foreach (var i in indicesByCountry[codeA])
                {
                    var a = clippedCells[i];
                    if (a.IsEmpty) continue;
                    foreach (var j in indicesByCountry[codeB])
                    {
                        var b = clippedCells[j];
                        if (b.IsEmpty) continue;
                        if (ShareBoundarySegment(a, b))
                            adjacency.Add((Math.Min(i, j), Math.Max(i, j)));
                    }
                }
            }
        }

        var degree = new int[cities.Count];
        foreach (var (a, b) in adjacency)
        {
            degree[a]++;
            degree[b]++;
        }

        var suspicious = cities
            .Select((city, index) => new { city, index, degree = degree[index] })
            .Where(x => x.degree <= 1)
            .ToList();

        if (suspicious.Count > 0)
        {
            Console.WriteLine(
                $"Voronoi adjacency warning: {suspicious.Count} cell(s) have <= 1 neighbour: " +
                string.Join(", ", suspicious.Take(20).Select(x => $"{x.city.Name}({x.degree})")) +
                (suspicious.Count > 20 ? "…" : ""));
        }

        var cellPayload = cities.Select((city, i) => new
        {
            id = city.Id,
            name = city.Name,
            country = city.Country,
            territoryCode = AssignedTerritoryCode(city),
            ownerCode = OwnerCode(AssignedTerritoryCode(city)),
            lat = city.Lat,
            lon = city.Lon,
            population = city.Population,
            geometry = GeometryToGeoJson(clippedCells[i])
        }).ToList();

        var edgePayload = adjacency
            .OrderBy(x => x.A).ThenBy(x => x.B)
            .Select(x => new
            {
                a = cities[x.A].Id,
                b = cities[x.B].Id,
                foreign = OwnerCode(AssignedTerritoryCode(cities[x.A])) != OwnerCode(AssignedTerritoryCode(cities[x.B])),
                aOwner = OwnerCode(AssignedTerritoryCode(cities[x.A])),
                bOwner = OwnerCode(AssignedTerritoryCode(cities[x.B])),
                km = Math.Round(Geo.Km(cities[x.A], cities[x.B]), 1)
            }).ToList();

        var jsonCells = JsonSerializer.Serialize(cellPayload);
        var jsonEdges = JsonSerializer.Serialize(edgePayload);
        var quotaText = $"{cities.Count:N0} villes · {selected.Count} pays/territoires";

        var html = """
<!doctype html><html lang="fr"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="refresh" content="0; url=territory-lab.html">
<title>World Conquest — Voronoï Lab</title>
<style>body{font-family:system-ui;background:#071022;color:#eef3ff;padding:2rem}a{color:#9ecbff}</style>
</head><body>
<p>Le laboratoire Voronoï mondial est désormais intégré au Territory Lab.</p>
<p><a href="territory-lab.html">Ouvrir le Territory Lab</a></p>
</body></html>
""";

        Directory.CreateDirectory(outDir);
        await File.WriteAllTextAsync(Path.Combine(outDir, "voronoi.html"), html);
        await File.WriteAllTextAsync(
            Path.Combine(outDir, "voronoi-graph.json"),
            JsonSerializer.Serialize(
                new
                {
                    populationWeight,
                    quotas,
                    referenceLat = referenceLat * 180.0 / Math.PI,
                    generation = "worldwide country-constrained Voronoi formula C",
                    borderSource = "Natural Earth 1:10m admin-0 countries",
                    terrestrialAdjacencyCount = adjacency.Count,
                    cells = cellPayload,
                    edges = edgePayload
                }));

        var foreignEdges = edgePayload.Count(e => e.foreign);

        await WriteTerritoryAuditAsync(
            outDir,
            cities,
            clippedCells,
            adjacency,
            degree,
            countryTerritories,
            AssignedTerritoryCode);

        Console.WriteLine(
            $"Voronoi lab: {cities.Count} country-constrained cells, " +
            $"{edgePayload.Count} terrestrial adjacencies, {foreignEdges} cross-border adjacencies");
    }

    static async Task WriteTerritoryAuditAsync(
        string outDir,
        IReadOnlyList<City> cities,
        IReadOnlyList<Geometry> cells,
        IReadOnlySet<(int A, int B)> adjacency,
        IReadOnlyList<int> degree,
        IReadOnlyDictionary<string, Geometry> countryTerritories,
        Func<City, string> assignedTerritoryCode)
    {
        var empty = new List<object>();
        var invalid = new List<object>();
        var seedOutside = new List<object>();
        var seedDiagnostics = new List<object>();
        var lowDegree = new List<object>();

        for (var i = 0; i < cities.Count; i++)
        {
            var city = cities[i];
            var geometry = cells[i];

            var seed = GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat));
            var territory = countryTerritories[assignedTerritoryCode(city)];
            var seedInTerritory = territory.Covers(seed);
            var distanceToTerritory = seedInTerritory ? 0.0 : territory.Distance(seed);

            if (geometry.IsEmpty || geometry.Dimension != Dimension.Surface || geometry.Area <= 0)
                empty.Add(new
                {
                    city.Id,
                    city.Name,
                    city.Country,
                    territoryCode = assignedTerritoryCode(city),
                    city.Lat,
                    city.Lon,
                    seedInTerritory,
                    distanceToTerritoryDegrees = Math.Round(distanceToTerritory, 6)
                });

            if (!geometry.IsEmpty && !geometry.IsValid)
                invalid.Add(new { city.Id, city.Name, city.Country });

            if (!geometry.IsEmpty && !geometry.Covers(seed))
            {
                var distanceToCell = geometry.Distance(seed);
                var classification = seedInTerritory
                    ? "seed_inside_territory_but_outside_cell"
                    : "seed_outside_territory";

                var diagnostic = new
                {
                    city.Id,
                    city.Name,
                    city.Country,
                    city.Lat,
                    city.Lon,
                    classification,
                    seedInTerritory,
                    distanceToTerritoryDegrees = Math.Round(distanceToTerritory, 6),
                    distanceToCellDegrees = Math.Round(distanceToCell, 6),
                    cellAreaDegrees2 = Math.Round(geometry.Area, 8)
                };

                seedOutside.Add(diagnostic);
                seedDiagnostics.Add(diagnostic);
            }

            if (degree[i] <= 1)
                lowDegree.Add(new
                {
                    city.Id,
                    city.Name,
                    city.Country,
                    territoryCode = assignedTerritoryCode(city),
                    degree = degree[i],
                    city.Lat,
                    city.Lon
                });
        }

        var idDuplicates = cities
            .GroupBy(x => x.Id)
            .Where(g => g.Count() > 1)
            .Select(g => new
            {
                id = g.Key,
                occurrences = g.Count(),
                cities = g.Select(x => new { x.Name, x.Country }).ToArray()
            })
            .ToArray();

        var selfEdges = adjacency.Count(x => x.A == x.B);
        var invalidEdgeIndices = adjacency.Count(x =>
            x.A < 0 || x.B < 0 || x.A >= cities.Count || x.B >= cities.Count);

        var degreeHistogram = degree
            .GroupBy(x => x)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key.ToString(CultureInfo.InvariantCulture), g => g.Count());

        var components = new List<List<int>>();
        var neighbours = Enumerable.Range(0, cities.Count)
            .Select(_ => new List<int>())
            .ToArray();

        foreach (var (a, b) in adjacency)
        {
            if (a < 0 || b < 0 || a >= cities.Count || b >= cities.Count || a == b) continue;
            neighbours[a].Add(b);
            neighbours[b].Add(a);
        }

        var visited = new bool[cities.Count];
        for (var start = 0; start < cities.Count; start++)
        {
            if (visited[start]) continue;
            var component = new List<int>();
            var stack = new Stack<int>();
            stack.Push(start);
            visited[start] = true;

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                component.Add(current);
                foreach (var next in neighbours[current])
                {
                    if (visited[next]) continue;
                    visited[next] = true;
                    stack.Push(next);
                }
            }

            components.Add(component);
        }

        var componentSummary = components
            .OrderByDescending(x => x.Count)
            .Select((component, index) => new
            {
                component = index + 1,
                cellCount = component.Count,
                countries = component
                    .Select(i => cities[i].Country)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x)
                    .ToArray(),
                sampleCities = component
                    .Take(8)
                    .Select(i => new { cities[i].Id, cities[i].Name, cities[i].Country })
                    .ToArray()
            })
            .ToArray();

        var territoryCoverage = cities
            .Select((city, index) => (city, index))
            .GroupBy(x => assignedTerritoryCode(x.city), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var union = UnaryUnionOp.Union(g.Select(x => cells[x.index]).Where(x => !x.IsEmpty).ToArray());
                var target = countryTerritories[g.Key];
                var targetArea = Math.Max(1e-12, target.Area);
                var unionArea = Math.Max(0.0, union.Area);

                // For the audit we only need a robust coverage diagnostic.
                // Overlay Difference can throw on tiny non-noded intersections
                // created by floating-point clipping. Use area delta as the
                // primary metric and keep topology overlay out of the audit path.
                var areaDeltaRatio = Math.Abs(unionArea - target.Area) / targetArea;

                return new
                {
                    territoryCode = g.Key,
                    cityCount = g.Count(),
                    targetAreaDegrees2 = Math.Round(target.Area, 8),
                    unionAreaDegrees2 = Math.Round(unionArea, 8),
                    areaDeltaRatio = Math.Round(areaDeltaRatio, 8)
                };
            })
            .ToArray();

        var coverageWarnings = territoryCoverage
            .Where(x => x.areaDeltaRatio > 1e-6)
            .OrderByDescending(x => x.areaDeltaRatio)
            .ToArray();

        var seedOutsideTerritoryCount = seedDiagnostics.Count(x =>
        {
            var json = JsonSerializer.Serialize(x);
            return json.Contains("\"classification\":\"seed_outside_territory\"", StringComparison.Ordinal);
        });
        var seedInsideTerritoryOutsideCellCount = seedDiagnostics.Count - seedOutsideTerritoryCount;

        var emptyOutsideTerritoryCount = empty.Count(x =>
        {
            var json = JsonSerializer.Serialize(x);
            return json.Contains("\"seedInTerritory\":false", StringComparison.Ordinal);
        });
        var emptyInsideTerritoryCount = empty.Count - emptyOutsideTerritoryCount;

        var maxDegree = degree.Count == 0 ? 0 : degree.Max();
        var meanDegree = degree.Count == 0 ? 0 : degree.Average();

        var audit = new
        {
            generatedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            status = "diagnostic",
            summary = new
            {
                cellCount = cities.Count,
                territoryCount = cities.Select(assignedTerritoryCode).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                edgeCount = adjacency.Count,
                meanDegree = Math.Round(meanDegree, 3),
                maxDegree,
                zeroNeighbourCount = degree.Count(x => x == 0),
                oneNeighbourCount = degree.Count(x => x == 1),
                emptyGeometryCount = empty.Count,
                invalidGeometryCount = invalid.Count,
                seedOutsideCellCount = seedOutside.Count,
                seedOutsideTerritoryCount,
                seedInsideTerritoryOutsideCellCount,
                emptyCellSeedOutsideTerritoryCount = emptyOutsideTerritoryCount,
                emptyCellSeedInsideTerritoryCount = emptyInsideTerritoryCount,
                duplicateCityIdCount = idDuplicates.Length,
                selfEdgeCount = selfEdges,
                invalidEdgeIndexCount = invalidEdgeIndices,
                connectedComponentCount = components.Count,
                coverageWarningCount = coverageWarnings.Length
            },
            degreeHistogram,
            zeroOrOneNeighbourCities = lowDegree,
            emptyGeometries = empty,
            invalidGeometries = invalid,
            seedsOutsideCells = seedOutside,
            seedDiagnosticSummary = new
            {
                outsideTerritory = seedOutsideTerritoryCount,
                insideTerritoryButOutsideCell = seedInsideTerritoryOutsideCellCount,
                emptyCellSeedOutsideTerritory = emptyOutsideTerritoryCount,
                emptyCellSeedInsideTerritory = emptyInsideTerritoryCount
            },
            duplicateCityIds = idDuplicates,
            connectedComponents = componentSummary,
            territoryCoverageWarnings = coverageWarnings
        };

        await File.WriteAllTextAsync(
            Path.Combine(outDir, "territory-audit.json"),
            JsonSerializer.Serialize(audit, new JsonSerializerOptions { WriteIndented = true }));

        var md = new StringBuilder();
        md.AppendLine("# World Conquest — territorial graph audit");
        md.AppendLine();
        md.AppendLine("**Status: DIAGNOSTIC.** This report measures the generated worldwide Voronoi/adjacency graph; it does not automatically classify every low-degree island as an error.");
        md.AppendLine();
        md.AppendLine($"- Cells: **{cities.Count:N0}**");
        md.AppendLine($"- Territories: **{audit.summary.territoryCount:N0}**");
        md.AppendLine($"- Terrestrial edges: **{adjacency.Count:N0}**");
        md.AppendLine($"- Mean degree: **{meanDegree:F2}**");
        md.AppendLine($"- Max degree: **{maxDegree}**");
        md.AppendLine($"- 0-neighbour cells: **{audit.summary.zeroNeighbourCount:N0}**");
        md.AppendLine($"- 1-neighbour cells: **{audit.summary.oneNeighbourCount:N0}**");
        md.AppendLine($"- Empty geometries: **{empty.Count:N0}**");
        md.AppendLine($"- Invalid geometries: **{invalid.Count:N0}**");
        md.AppendLine($"- Seeds outside their cell: **{seedOutside.Count:N0}**");
        md.AppendLine($"  - already outside Natural Earth territory: **{seedOutsideTerritoryCount:N0}**");
        md.AppendLine($"  - inside territory but outside final cell: **{seedInsideTerritoryOutsideCellCount:N0}**");
        md.AppendLine($"- Empty-cell seeds outside territory: **{emptyOutsideTerritoryCount:N0}**");
        md.AppendLine($"- Empty-cell seeds inside territory: **{emptyInsideTerritoryCount:N0}**");
        md.AppendLine($"- Duplicate city ids: **{idDuplicates.Length:N0}**");
        md.AppendLine($"- Connected terrestrial components: **{components.Count:N0}**");
        md.AppendLine($"- Territory coverage warnings: **{coverageWarnings.Length:N0}**");
        md.AppendLine();
        md.AppendLine("## Cells with 0 or 1 terrestrial neighbour");
        md.AppendLine();
        foreach (dynamic x in lowDegree)
            md.AppendLine($"- {x.Name} ({x.Country}) — degree {x.degree} — id {x.Id}");
        md.AppendLine();
        md.AppendLine("## Seeds outside their generated cell");
        md.AppendLine();
        if (seedOutside.Count == 0) md.AppendLine("- None.");
        else foreach (dynamic x in seedOutside) md.AppendLine($"- {x.Name} ({x.Country}) — id {x.Id}");
        md.AppendLine();
        md.AppendLine("## Territory coverage warnings");
        md.AppendLine();
        if (coverageWarnings.Length == 0) md.AppendLine("- None.");
        else
        {
            foreach (var x in coverageWarnings.Take(100))
                md.AppendLine($"- {x.territoryCode}: area delta {x.areaDeltaRatio:P6}");
        }

        await File.WriteAllTextAsync(Path.Combine(outDir, "territory-audit.md"), md.ToString());

        Console.WriteLine(
            $"Territory audit: degree<=1={lowDegree.Count}, empty={empty.Count}, invalid={invalid.Count}, " +
            $"seedOutside={seedOutside.Count}, components={components.Count}, coverageWarnings={coverageWarnings.Length}.");
    }

    static Polygon ToPolygon(List<Pt> poly, double cosLat)
    {
        if (poly.Count < 3) return GeometryFactory.CreatePolygon();

        var coords = poly
            .Select(p => new Coordinate(p.X / cosLat, p.Y))
            .ToList();

        if (!coords[0].Equals2D(coords[^1]))
            coords.Add(new Coordinate(coords[0]));

        return GeometryFactory.CreatePolygon(coords.ToArray());
    }

    static object? GeometryToGeoJson(Geometry geometry, int coordinateDecimals = 5)
    {
        if (geometry.IsEmpty) return null;

        var prepared = PrepareGeoJsonGeometry(geometry, coordinateDecimals);
        var polygons = new List<Polygon>();
        CollectPolygonParts(prepared, polygons);
        if (polygons.Count == 0) return null;

        object Coordinates(Coordinate[] coords) =>
            coords.Select(c => new[] { c.X, c.Y }).ToArray();

        object PolygonCoordinates(Polygon polygon)
        {
            var rings = new List<object> { Coordinates(polygon.ExteriorRing.Coordinates) };
            for (var i = 0; i < polygon.NumInteriorRings; i++)
                rings.Add(Coordinates(polygon.GetInteriorRingN(i).Coordinates));
            return rings;
        }

        if (polygons.Count == 1)
            return new { type = "Polygon", coordinates = PolygonCoordinates(polygons[0]) };

        return new
        {
            type = "MultiPolygon",
            coordinates = polygons.Select(PolygonCoordinates).ToArray()
        };
    }

    private static Geometry PrepareGeoJsonGeometry(Geometry geometry, int coordinateDecimals = 5)
    {
        var sourcePolygons = new List<Polygon>();
        CollectPolygonParts(geometry, sourcePolygons);
        if (sourcePolygons.Count == 0) return GeometryFactory.CreatePolygon();

        Geometry BuildPolygonal(IEnumerable<Polygon> parts)
        {
            var values = parts.ToArray();
            return values.Length switch
            {
                0 => GeometryFactory.CreatePolygon(),
                1 => values[0],
                _ => GeometryFactory.CreateMultiPolygon(values)
            };
        }

        LinearRing RoundRing(LinearRing ring)
        {
            var coordinates = ring.Coordinates
                .Select(point => new Coordinate(Math.Round(point.X, coordinateDecimals), Math.Round(point.Y, coordinateDecimals)))
                .ToArray();
            return GeometryFactory.CreateLinearRing(coordinates);
        }

        Polygon RoundPolygon(Polygon polygon)
        {
            var shell = RoundRing((LinearRing)polygon.ExteriorRing);
            var holes = Enumerable.Range(0, polygon.NumInteriorRings)
                .Select(i => RoundRing((LinearRing)polygon.GetInteriorRingN(i)))
                .ToArray();
            return GeometryFactory.CreatePolygon(shell, holes);
        }

        var original = BuildPolygonal(sourcePolygons);
        Geometry rounded;
        try
        {
            rounded = BuildPolygonal(sourcePolygons.Select(RoundPolygon));
        }
        catch
        {
            // If coordinate rounding collapses a ring, retain its valid full-precision geometry.
            if (original.IsValid) return original;
            throw;
        }

        if (rounded.IsValid) return rounded;

        Geometry repaired;
        try
        {
            repaired = rounded.Buffer(0);
        }
        catch
        {
            if (original.IsValid) return original;
            throw;
        }

        if (HasSamePolygonStructure(rounded, repaired) && repaired.IsValid)
            return repaired;

        // A repair that removes an island or changes a hole is less safe than
        // retaining the original, already-validated full-precision geometry.
        if (original.IsValid) return original;

        try
        {
            repaired = original.Buffer(0);
            if (HasSamePolygonStructure(original, repaired) && repaired.IsValid)
                return repaired;
        }
        catch
        {
            // The explicit failure below preserves the cell rather than writing invalid GeoJSON.
        }

        throw new InvalidOperationException("GeoJSON precision reduction produced invalid polygon geometry and no structure-preserving repair was possible.");
    }

    private static bool HasSamePolygonStructure(Geometry before, Geometry after)
    {
        var beforeParts = new List<Polygon>();
        var afterParts = new List<Polygon>();
        CollectPolygonParts(before, beforeParts);
        CollectPolygonParts(after, afterParts);
        return beforeParts.Count == afterParts.Count &&
               beforeParts.Sum(polygon => polygon.NumInteriorRings) ==
               afterParts.Sum(polygon => polygon.NumInteriorRings);
    }

    private static void CollectPolygonParts(Geometry geometry, ICollection<Polygon> output)
    {
        if (geometry.IsEmpty) return;
        if (geometry is Polygon polygon)
        {
            output.Add(polygon);
            return;
        }

        if (geometry is not GeometryCollection) return;
        for (var i = 0; i < geometry.NumGeometries; i++)
            CollectPolygonParts(geometry.GetGeometryN(i), output);
    }

    public static void RunSerializationSelfTests()
    {
        const long doualaId = 2232593;
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine("docs", "voronoi-graph.json")));
        var cells = document.RootElement.GetProperty("cells").EnumerateArray().ToArray();
        var target = cells.SingleOrDefault(cell => cell.GetProperty("id").GetInt64() == doualaId);
        if (target.ValueKind == JsonValueKind.Undefined)
            throw new InvalidOperationException("Serialization self-test failed: the published Douala fixture is missing.");

        var source = ParseGeoJsonGeometry(target.GetProperty("geometry"))
            ?? throw new InvalidOperationException("Serialization self-test failed: Douala has no polygon geometry.");
        var sourceComponents = new List<Polygon>();
        CollectPolygonParts(source, sourceComponents);
        var prepared = PrepareGeoJsonGeometry(source);
        var preparedComponents = new List<Polygon>();
        CollectPolygonParts(prepared, preparedComponents);

        if (prepared.IsEmpty || !prepared.IsValid ||
            preparedComponents.Count != sourceComponents.Count ||
            preparedComponents.Sum(polygon => polygon.NumInteriorRings) !=
            sourceComponents.Sum(polygon => polygon.NumInteriorRings))
            throw new InvalidOperationException("Serialization self-test failed: Douala precision handling invalidated or removed a component.");

        var seed = GeometryFactory.CreatePoint(new Coordinate(
            target.GetProperty("lon").GetDouble(), target.GetProperty("lat").GetDouble()));
        if (!prepared.Covers(seed))
            throw new InvalidOperationException("Serialization self-test failed: Douala no longer covers its selected city.");

        var cellById = cells.ToDictionary(cell => cell.GetProperty("id").GetInt64());
        var neighborIds = document.RootElement.GetProperty("edges").EnumerateArray()
            .Where(edge => edge.GetProperty("a").GetInt64() == doualaId ||
                           edge.GetProperty("b").GetInt64() == doualaId)
            .Select(edge => edge.GetProperty("a").GetInt64() == doualaId
                ? edge.GetProperty("b").GetInt64()
                : edge.GetProperty("a").GetInt64())
            .Distinct()
            .ToArray();
        if (neighborIds.Length == 0)
            throw new InvalidOperationException("Serialization self-test failed: Douala has no source adjacencies to check.");

        foreach (var neighborId in neighborIds)
        {
            var neighbor = ParseGeoJsonGeometry(cellById[neighborId].GetProperty("geometry"))
                ?? throw new InvalidOperationException($"Serialization self-test failed: neighbor {neighborId} has no polygon geometry.");
            if (!ShareBoundarySegment(prepared, neighbor))
                throw new InvalidOperationException($"Serialization self-test failed: Douala lost its source adjacency with cell {neighborId}.");
        }

        var sourceValidityError = new NetTopologySuite.Operation.Valid.IsValidOp(source).ValidationError;
        var sourceValidityMessage = sourceValidityError?.Message ?? "none";
        var sourceErrorCoordinate = sourceValidityError?.Coordinate is { } errorCoordinate
            ? "(" + errorCoordinate.X.ToString("R", CultureInfo.InvariantCulture) + "," +
              errorCoordinate.Y.ToString("R", CultureInfo.InvariantCulture) + ")"
            : "none";
        var areaDelta = (prepared.Area - source.Area).ToString("R", CultureInfo.InvariantCulture);
        Console.WriteLine(
            $"GeoJSON precision diagnostic: Douala sourceValid={source.IsValid}; " +
            $"sourceValidityError={sourceValidityMessage}; sourceErrorCoordinate={sourceErrorCoordinate}; " +
            $"preparedValid={prepared.IsValid}; areaDeltaDeg2={areaDelta}; " +
            $"coversSeed={prepared.Covers(seed)}; components={preparedComponents.Count}; sourceAdjacencies={neighborIds.Length}.");
    }

    static async Task ApplyMissingIslandPatchesAsync(
        HttpClient http,
        IDictionary<string, Geometry> territories,
        IReadOnlyList<City> cities,
        Func<City, string> territoryCodeForCity)
    {
        var targets = cities.Where(c => MissingIslandCityIds.Contains(c.Id)).ToArray();
        if (targets.Length == 0) return;

        var cacheDir = Path.Combine("data", "raw", "natural-earth");
        Directory.CreateDirectory(cacheDir);
        var fileName = "ne_10m_minor_islands.geojson";
        var path = Path.Combine(cacheDir, fileName);
        if (!File.Exists(path))
        {
            var url =
                "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/" + fileName;
            var json = await http.GetStringAsync(url);
            await File.WriteAllTextAsync(path, json);
        }

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var islandGeometries = document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => ParseGeoJsonGeometry(feature.GetProperty("geometry")))
            .Where(g => g is not null && !g.IsEmpty)
            .Cast<Geometry>()
            .ToArray();

        foreach (var city in targets)
        {
            var territoryCode = territoryCodeForCity(city);
            if (!territories.TryGetValue(territoryCode, out var territory)) continue;

            var seed = GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat));
            if (territory.Covers(seed)) continue;

            var matches = islandGeometries
                .Select(g => new { Geometry = g, Distance = g.Distance(seed) })
                .Where(x => x.Geometry.Covers(seed) || x.Distance <= 0.08)
                .OrderBy(x => x.Distance)
                .ThenBy(x => x.Geometry.Area)
                .ToArray();

            if (matches.Length == 0)
            {
                Console.WriteLine(
                    $"Minor-island patch unresolved: {city.Name} ({territoryCode}) — no Natural Earth island near seed.");
                continue;
            }

            // Use every polygon effectively touching the seed cluster. This keeps
            // archipelago fragments together without inventing synthetic land.
            var bestDistance = matches[0].Distance;
            var patchParts = matches
                .Where(x => x.Distance <= Math.Max(0.01, bestDistance + 0.01))
                .Select(x => x.Geometry)
                .ToArray();

            var patch = UnaryUnionOp.Union(patchParts);
            Geometry merged;
            try
            {
                merged = UnaryUnionOp.Union(new[] { territory, patch });
            }
            catch
            {
                merged = UnaryUnionOp.Union(new[] { territory.Buffer(0), patch.Buffer(0) });
            }

            if (!merged.IsValid) merged = merged.Buffer(0);
            territories[territoryCode] = merged;

            Console.WriteLine(
                $"Minor-island patch: {city.Name} ({territoryCode}) +{patchParts.Length} polygon(s), " +
                $"nearest={bestDistance:F4}°.");
        }
    }

    static async Task<Dictionary<string, Geometry>> LoadCountryTerritoriesAsync(
        HttpClient http,
        IEnumerable<string> countryCodes)
    {
        var wanted = countryCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var partsByCode = wanted.ToDictionary(
            code => code,
            _ => new List<Geometry>(),
            StringComparer.OrdinalIgnoreCase);
        var cacheDir = Path.Combine("data", "raw", "natural-earth");
        Directory.CreateDirectory(cacheDir);

        // Do not stop at the first layer that resolves a territory. Natural Earth
        // splits some islands, overseas units and disputed areas across countries,
        // map-units and subunits. Accumulate every matching polygon from all three
        // layers, then union them per territory.
        var sources = new[]
        {
            "ne_10m_admin_0_countries_iso.geojson",
            "ne_10m_admin_0_map_units.geojson",
            "ne_10m_admin_0_map_subunits.geojson",
            "ne_10m_admin_0_scale_rank_minor_islands.geojson"
        };

        foreach (var fileName in sources)
        {
            var path = Path.Combine(cacheDir, fileName);
            if (!File.Exists(path))
            {
                var url =
                    "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/" + fileName;
                var json = await http.GetStringAsync(url);
                await File.WriteAllTextAsync(path, json);
            }

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var matchedFeatures = 0;

            foreach (var feature in document.RootElement.GetProperty("features").EnumerateArray())
            {
                var properties = feature.GetProperty("properties");
                var codes = ReadTerritoryCodes(properties, wanted).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (codes.Length == 0) continue;

                var geometry = ParseGeoJsonGeometry(feature.GetProperty("geometry"));
                if (geometry is null || geometry.IsEmpty) continue;

                foreach (var code in codes)
                    partsByCode[code].Add(geometry);

                matchedFeatures++;
            }

            Console.WriteLine(
                $"Natural Earth territory source {fileName}: {matchedFeatures:N0} matching feature(s).");
        }

        Geometry? crimeaOverride = null;
        var westernSaharaCandidates = new List<Geometry>();
        if (wanted.Contains(CrimeaTerritoryCode) || wanted.Contains("EH"))
        {
            var disputedFile = "ne_10m_admin_0_disputed_areas.geojson";
            var disputedPath = Path.Combine(cacheDir, disputedFile);
            if (!File.Exists(disputedPath))
            {
                var url =
                    "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/" + disputedFile;
                var json = await http.GetStringAsync(url);
                await File.WriteAllTextAsync(disputedPath, json);
            }

            using var disputedDocument = JsonDocument.Parse(await File.ReadAllTextAsync(disputedPath));
            foreach (var feature in disputedDocument.RootElement.GetProperty("features").EnumerateArray())
            {
                var properties = feature.GetProperty("properties");

                string? ReadString(string key) =>
                    properties.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString()
                        : null;

                var name = ReadString("NAME");
                var nameLong = ReadString("NAME_LONG");
                var subunit = ReadString("SUBUNIT");
                var breakName = ReadString("BRK_NAME");
                var nameSort = ReadString("NAME_SORT");
                var isoA2Eh = ReadString("ISO_A2_EH");

                var geometry = ParseGeoJsonGeometry(feature.GetProperty("geometry"));
                if (geometry is null || geometry.IsEmpty) continue;

                if (wanted.Contains(CrimeaTerritoryCode) &&
                    new[] { name, nameLong, subunit, breakName }
                        .Any(x => string.Equals(x, "Crimea", StringComparison.OrdinalIgnoreCase)))
                {
                    crimeaOverride = geometry;
                }

                if (wanted.Contains("EH") &&
                    (string.Equals(isoA2Eh, "EH", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(nameSort, "Western Sahara", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(breakName, "W. Sahara", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(nameLong, "Western Sahara", StringComparison.OrdinalIgnoreCase)))
                {
                    westernSaharaCandidates.Add(geometry);
                }

            }
        }

        var result = new Dictionary<string, Geometry>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in wanted.OrderBy(x => x))
        {
            var parts = partsByCode[code];
            if (parts.Count == 0) continue;

            Geometry geometry;
            try
            {
                geometry = UnaryUnionOp.Union(parts);
            }
            catch
            {
                geometry = UnaryUnionOp.Union(parts.Select(x => x.Buffer(0)).ToArray());
            }

            if (!geometry.IsValid) geometry = geometry.Buffer(0);
            result[code] = geometry;
        }

        if (crimeaOverride is not null)
        {
            var geometry = crimeaOverride.IsValid ? crimeaOverride : crimeaOverride.Buffer(0);
            result[CrimeaTerritoryCode] = geometry;
            Console.WriteLine("World Conquest territory override: Crimea -> XC.");
        }

        if (wanted.Contains("EH"))
        {
            // Natural Earth exposes several Western Sahara disputed-area features.
            // Some are only partial administration/claim geometries. For gameplay,
            // World Conquest treats the full geographic territory as independent.
            // Select the largest Western-Sahara-labelled disputed polygon: this is
            // the complete territory with the straight northern boundary around 27.66°N.
            if (westernSaharaCandidates.Count == 0)
                throw new InvalidOperationException(
                    "Western Sahara disputed geometries missing from Natural Earth.");

            Geometry eh;
            try
            {
                eh = UnaryUnionOp.Union(westernSaharaCandidates);
            }
            catch
            {
                eh = UnaryUnionOp.Union(
                    westernSaharaCandidates.Select(g => g.Buffer(0)).ToArray());
            }

            if (!eh.IsValid) eh = eh.Buffer(0);
            result["EH"] = eh;

            if (result.TryGetValue("MA", out var morocco))
            {
                Geometry trimmedMorocco;
                try
                {
                    trimmedMorocco = morocco.Difference(eh);
                }
                catch
                {
                    trimmedMorocco = morocco.Buffer(0).Difference(eh.Buffer(0));
                }

                if (!trimmedMorocco.IsValid) trimmedMorocco = trimmedMorocco.Buffer(0);
                result["MA"] = trimmedMorocco;
            }

            Console.WriteLine(
                $"World Conquest territory override: union of {westernSaharaCandidates.Count} Western Sahara feature(s) -> EH " +
                $"(area={eh.Area:F4}), removed from MA.");
        }

        var missing = wanted.Where(code => !result.ContainsKey(code)).OrderBy(x => x).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException(
                "Natural Earth territory mapping missing for: " + string.Join(", ", missing));

        Console.WriteLine($"Natural Earth territories loaded from merged sources: {result.Count}/{wanted.Count}.");
        return result;
    }

    public static async Task RunTerritorySourceProvenanceAuditAsync(
        string outDir,
        bool exclusiveOverlayOnly = false,
        bool adjacencyDeltaOnly = false,
        bool phase13Qualification = false)
    {
        var total = Stopwatch.StartNew();
        void AtomicWriteCheckpoint(string path, string contents)
        {
            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, contents);
            File.Move(temporaryPath, path, overwrite: true);
        }
        const double adjacencyLengthFloorDegrees = 1e-6;
        const double areaReportFloorKm2 = 1e-9;
        var focusedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SL", "SO", "KR", "RU", "XC", "CM", "CN", "CY", "DZ", "GB", "SH", "IO",
            "RS", "XK", "NO", "SJ", "AE", "IR", "SB", "SG", "SR"
        };
        var sources = new[]
        {
            "ne_10m_admin_0_countries_iso.geojson",
            "ne_10m_admin_0_map_units.geojson",
            "ne_10m_admin_0_map_subunits.geojson",
            "ne_10m_admin_0_scale_rank_minor_islands.geojson"
        };
        var disputedFile = "ne_10m_admin_0_disputed_areas.geojson";
        var cacheDir = Path.Combine("data", "raw", "natural-earth");
        Directory.CreateDirectory(cacheDir);

        var graphPath = Path.Combine("docs", "voronoi-graph.json");
        var graphBytes = await File.ReadAllBytesAsync(graphPath);
        var sourceGraphSha256 = Convert.ToHexString(SHA256.HashData(graphBytes)).ToLowerInvariant();
        using var graphDocument = JsonDocument.Parse(graphBytes);
        var cells = graphDocument.RootElement.GetProperty("cells").EnumerateArray().ToArray();
        var cities = cells.Select(cell => new City(
            cell.GetProperty("id").GetInt64(),
            cell.GetProperty("name").GetString() ?? "",
            cell.GetProperty("country").GetString() ?? "",
            cell.GetProperty("lat").GetDouble(),
            cell.GetProperty("lon").GetDouble(),
            cell.TryGetProperty("population", out var population) ? population.GetInt64() : 0L)).ToArray();
        var territoryByCityId = cells.ToDictionary(
            cell => cell.GetProperty("id").GetInt64(),
            cell => cell.GetProperty("territoryCode").GetString() ?? "");
        var ownerCodeByCityId = cells.ToDictionary(
            cell => cell.GetProperty("id").GetInt64(),
            cell => cell.GetProperty("ownerCode").GetString() ?? cell.GetProperty("territoryCode").GetString() ?? "");
        var sourceCellEdges = graphDocument.RootElement.GetProperty("edges").EnumerateArray()
            .Select(edge => (A: edge.GetProperty("a").GetInt64(), B: edge.GetProperty("b").GetInt64()))
            .ToArray();
        string TerritoryPairKey(string a, string b) => string.CompareOrdinal(a, b) <= 0 ? a + "-" + b : b + "-" + a;
        var publishedTerritoryAdjacencies = sourceCellEdges
            .Where(edge => territoryByCityId.ContainsKey(edge.A) && territoryByCityId.ContainsKey(edge.B))
            .Select(edge => (A: territoryByCityId[edge.A], B: territoryByCityId[edge.B]))
            .Where(pair => !string.Equals(pair.A, pair.B, StringComparison.OrdinalIgnoreCase))
            .Select(pair => TerritoryPairKey(pair.A, pair.B))
            .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var wanted = territoryByCityId.Values
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (cells.Length != 9895 || wanted.Count != 243)
            throw new InvalidOperationException(
                $"Territory provenance expected 9,895 graph cells and 243 territories; found {cells.Length} and {wanted.Count}.");

        var allParts = CreateLayerMap(wanted, sources);
        var noPostalParts = wanted.ToDictionary(code => code, _ => new List<Geometry>(), StringComparer.OrdinalIgnoreCase);
        var targetFeatureAudit = new List<object>();
        var regionalIslandFeatureAudit = new List<object>();
        var postalOnlyFeatureAudit = new List<object>();
        var sourceHashes = new List<object>();
        Geometry? abuMusaGeometry = null;
        object? abuMusaFeatureIdentity = null;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };

        static string? ReadString(JsonElement properties, string key) =>
            properties.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        var sourceRead = Stopwatch.StartNew();
        foreach (var fileName in sources)
        {
            var path = Path.Combine(cacheDir, fileName);
            if (!File.Exists(path))
            {
                var url = "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/" + fileName;
                var bytes = await http.GetByteArrayAsync(url);
                await File.WriteAllBytesAsync(path, bytes);
            }

            var sourceBytes = await File.ReadAllBytesAsync(path);
            sourceHashes.Add(new
            {
                file = fileName,
                sourceUri = "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/" + fileName,
                upstreamRef = "master at acquisition; mutable upstream ref, exact content pinned by SHA-256",
                sha256 = Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant(),
                bytes = sourceBytes.Length
            });
            using var document = JsonDocument.Parse(sourceBytes);
            var matched = 0;
            var sourceFeatureIndex = -1;
            foreach (var feature in document.RootElement.GetProperty("features").EnumerateArray())
            {
                sourceFeatureIndex++;
                var properties = feature.GetProperty("properties");
                if (fileName == "ne_10m_admin_0_scale_rank_minor_islands.geojson")
                {
                    var brName = ReadString(properties, "sr_br_name");
                    var subunit = ReadString(properties, "sr_subunit");
                    var bbox = feature.TryGetProperty("bbox", out var bboxElement) &&
                        bboxElement.ValueKind == JsonValueKind.Array && bboxElement.GetArrayLength() >= 4
                        ? bboxElement.EnumerateArray().Select(value => value.GetDouble()).Take(4).ToArray()
                        : Array.Empty<double>();
                    Geometry? islandGeometry = bbox.Length == 4 ? null : ParseGeoJsonGeometry(feature.GetProperty("geometry"));
                    var featureBounds = bbox.Length == 4 ? bbox : islandGeometry is null ? Array.Empty<double>() : new[]
                    {
                        islandGeometry.EnvelopeInternal.MinX, islandGeometry.EnvelopeInternal.MinY,
                        islandGeometry.EnvelopeInternal.MaxX, islandGeometry.EnvelopeInternal.MaxY
                    };
                    var regionalWindow = featureBounds.Length == 4 && featureBounds[0] <= 57.0 && featureBounds[2] >= 53.0 &&
                        featureBounds[1] <= 28.0 && featureBounds[3] >= 24.0;
                    if (regionalWindow || (brName?.Contains("Abu Musa", StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (subunit?.Contains("Tunb", StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        islandGeometry ??= ParseGeoJsonGeometry(feature.GetProperty("geometry"));
                        var featureEnvelope = islandGeometry?.EnvelopeInternal;
                        regionalIslandFeatureAudit.Add(new
                        {
                            source = fileName,
                            sourceFeatureIndex,
                            naturalEarthId = feature.TryGetProperty("id", out var featureId) ? featureId.ToString() : null,
                            featureClass = ReadString(properties, "featurecla"),
                            sovA3 = ReadString(properties, "sr_sov_a3"),
                            adminA3 = ReadString(properties, "sr_adm0_a3"),
                            geoUnitA3 = ReadString(properties, "sr_gu_a3"),
                            subunit,
                            breakName = brName,
                            regionalAuditWindow = "53–57°E, 24–28°N; also include features explicitly named Abu Musa or Tunb",
                            scaleRank = properties.TryGetProperty("scalerank", out var scale) ? scale.GetInt32() : (int?)null,
                            bounds = featureEnvelope is null ? null : new[] { featureEnvelope.MinX, featureEnvelope.MinY, featureEnvelope.MaxX, featureEnvelope.MaxY },
                            areaKm2 = islandGeometry is null ? (double?)null : GeometryAreaKm2(islandGeometry)
                        });
                    }
                }
                var legacyCodes = ReadTerritoryCodes(properties, wanted, allowPostalFallback: true)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var codesWithoutPostal = ReadTerritoryCodes(properties, wanted, allowPostalFallback: false)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var codes = codesWithoutPostal.OrderBy(code => code, StringComparer.Ordinal).ToArray();
                var postalOnlyCodes = legacyCodes.Except(codes, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(code => code, StringComparer.Ordinal).ToArray();
                if (postalOnlyCodes.Length > 0)
                {
                    var postalGeometry = ParseGeoJsonGeometry(feature.GetProperty("geometry"));
                    var postalBounds = postalGeometry?.EnvelopeInternal;
                    postalOnlyFeatureAudit.Add(new
                    {
                        source = fileName,
                        sourceFeatureIndex,
                        postalOnlyTerritoryCodes = postalOnlyCodes,
                        postCode = ReadString(properties, "POSTAL"),
                        isoA2 = ReadString(properties, "ISO_A2"),
                        isoA2Eh = ReadString(properties, "ISO_A2_EH"),
                        worldBankA2 = ReadString(properties, "WB_A2"),
                        adm0A3 = ReadString(properties, "ADM0_A3"),
                        name = ReadString(properties, "NAME"),
                        admin = ReadString(properties, "ADMIN"),
                        subunit = ReadString(properties, "SUBUNIT"),
                        bounds = postalBounds is null ? null : new[] { postalBounds.MinX, postalBounds.MinY, postalBounds.MaxX, postalBounds.MaxY },
                        areaKm2 = postalGeometry is null ? (double?)null : GeometryAreaKm2(postalGeometry),
                        approvedExplicitMapping = false
                    });
                }
                if (codes.Length == 0) continue;

                var geometry = ParseGeoJsonGeometry(feature.GetProperty("geometry"));
                if (geometry is null || geometry.IsEmpty) continue;
                matched++;

                foreach (var code in legacyCodes)
                {
                    allParts[code][fileName].Add(geometry);
                }
                foreach (var code in codes)
                    noPostalParts[code].Add(geometry);

                var focusedMatches = legacyCodes.Where(focusedCodes.Contains).ToArray();
                if (focusedMatches.Length == 0) continue;
                var envelope = geometry.EnvelopeInternal;
                targetFeatureAudit.Add(new
                {
                    source = fileName,
                    sourceFeatureIndex,
                    featureId = feature.TryGetProperty("id", out var id) ? id.ToString() : null,
                    matchedTerritories = focusedMatches,
                    matchedWithoutPostalFallback = focusedMatches.Where(c => codesWithoutPostal.Contains(c)).ToArray(),
                    properties = new
                    {
                        name = ReadString(properties, "NAME"),
                        nameLong = ReadString(properties, "NAME_LONG"),
                        admin = ReadString(properties, "ADMIN"),
                        geounit = ReadString(properties, "GEOUNIT"),
                        subunit = ReadString(properties, "SUBUNIT"),
                        breakName = ReadString(properties, "BRK_NAME"),
                        formalEn = ReadString(properties, "FORMAL_EN"),
                        adm0A3 = ReadString(properties, "ADM0_A3"),
                        sovA3 = ReadString(properties, "SOV_A3"),
                        srSovA3 = ReadString(properties, "SR_SOV_A3"),
                        isoA2 = ReadString(properties, "ISO_A2"),
                        isoA2Eh = ReadString(properties, "ISO_A2_EH"),
                        wbA2 = ReadString(properties, "WB_A2"),
                        postal = ReadString(properties, "POSTAL")
                    },
                    bounds = new { minX = envelope.MinX, minY = envelope.MinY, maxX = envelope.MaxX, maxY = envelope.MaxY },
                    areaKm2 = GeometryAreaKm2(geometry)
                });
            }

            Console.WriteLine(
                $"Territory provenance: {fileName}, {matched:N0} relevant features, " +
                $"{sourceRead.Elapsed.TotalSeconds:F1}s elapsed.");
        }

        Geometry? crimeaOverride = null;
        var westernSaharaCandidates = new List<Geometry>();
        var disputedPath = Path.Combine(cacheDir, disputedFile);
        if (!File.Exists(disputedPath))
        {
            var url = "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/" + disputedFile;
            var bytes = await http.GetByteArrayAsync(url);
            await File.WriteAllBytesAsync(disputedPath, bytes);
        }

        var disputedBytes = await File.ReadAllBytesAsync(disputedPath);
        sourceHashes.Add(new
        {
            file = disputedFile,
            sourceUri = "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/" + disputedFile,
            upstreamRef = "master at acquisition; mutable upstream ref, exact content pinned by SHA-256",
            sha256 = Convert.ToHexString(SHA256.HashData(disputedBytes)).ToLowerInvariant(),
            bytes = disputedBytes.Length
        });
        using (var disputedDocument = JsonDocument.Parse(disputedBytes))
        {
            var disputedFeatureIndex = -1;
            foreach (var feature in disputedDocument.RootElement.GetProperty("features").EnumerateArray())
            {
                disputedFeatureIndex++;
                var properties = feature.GetProperty("properties");
                var name = ReadString(properties, "NAME");
                var nameLong = ReadString(properties, "NAME_LONG");
                var subunit = ReadString(properties, "SUBUNIT");
                var breakName = ReadString(properties, "BRK_NAME");
                var nameSort = ReadString(properties, "NAME_SORT");
                var isoA2Eh = ReadString(properties, "ISO_A2_EH");
                var geometry = ParseGeoJsonGeometry(feature.GetProperty("geometry"));
                if (geometry is null || geometry.IsEmpty) continue;

                if (string.Equals(breakName, "Abu Musa I.", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(nameLong, "Abu Musa", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "Abu Musa", StringComparison.OrdinalIgnoreCase))
                {
                    abuMusaGeometry = geometry;
                    var envelope = geometry.EnvelopeInternal;
                    abuMusaFeatureIdentity = new
                    {
                        source = disputedFile,
                        sourceFeatureIndex = disputedFeatureIndex,
                        naturalEarthId = feature.TryGetProperty("id", out var featureId) ? featureId.ToString() : null,
                        featureClass = ReadString(properties, "FEATURECLA"),
                        name, nameLong, admin = ReadString(properties, "ADMIN"),
                        geounit = ReadString(properties, "GEOUNIT"),
                        subunit, breakName,
                        sovereignA3 = ReadString(properties, "SOV_A3"),
                        adminA3 = ReadString(properties, "ADM0_A3"),
                        isoA2Eh,
                        areaKm2 = GeometryAreaKm2(geometry),
                        bounds = new[] { envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY }
                    };
                }

                if (new[] { name, nameLong, subunit, breakName }
                    .Any(value => string.Equals(value, "Crimea", StringComparison.OrdinalIgnoreCase)))
                    crimeaOverride = geometry;

                if (string.Equals(isoA2Eh, "EH", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(nameSort, "Western Sahara", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(breakName, "W. Sahara", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(nameLong, "Western Sahara", StringComparison.OrdinalIgnoreCase))
                    westernSaharaCandidates.Add(geometry);
            }
        }
        if (crimeaOverride is null)
            throw new InvalidOperationException("Territory provenance audit could not find the Natural Earth Crimea override.");
        if (wanted.Contains("EH") && westernSaharaCandidates.Count == 0)
            throw new InvalidOperationException("Territory provenance audit could not find the Natural Earth Western Sahara source geometries.");

        Geometry Union(IEnumerable<Geometry> geometries)
        {
            var parts = geometries.Where(geometry => !geometry.IsEmpty).ToArray();
            if (parts.Length == 0) return GeometryFactory.CreatePolygon();
            Geometry merged;
            try { merged = UnaryUnionOp.Union(parts); }
            catch { merged = UnaryUnionOp.Union(parts.Select(geometry => geometry.Buffer(0)).ToArray()); }
            return merged.IsValid ? merged : merged.Buffer(0);
        }

        Geometry Difference(Geometry left, Geometry right)
        {
            try
            {
                var result = left.Difference(right);
                return result.IsValid ? result : result.Buffer(0);
            }
            catch
            {
                var result = left.Buffer(0).Difference(right.Buffer(0));
                return result.IsValid ? result : result.Buffer(0);
            }
        }

        Geometry Intersection(Geometry left, Geometry right)
        {
            try { return left.Intersection(right); }
            catch { return left.Buffer(0).Intersection(right.Buffer(0)); }
        }

        Dictionary<string, Geometry> BuildMasks(
            Func<string, IEnumerable<Geometry>> getParts,
            Func<string, string?> firstLayer)
        {
            var masks = new Dictionary<string, Geometry>(StringComparer.OrdinalIgnoreCase);
            foreach (var code in wanted.OrderBy(value => value, StringComparer.Ordinal))
                masks[code] = Union(getParts(code));

            if (wanted.Contains("XC"))
                masks["XC"] = crimeaOverride;
            if (wanted.Contains("EH"))
            {
                masks["EH"] = Union(westernSaharaCandidates);
                if (masks.TryGetValue("MA", out var morocco))
                    masks["MA"] = Difference(morocco, masks["EH"]);
            }
            return masks;
        }

        var currentMasks = BuildMasks(
            code => sources.SelectMany(source => allParts[code][source]),
            _ => null);
        var firstResolvedMasks = BuildMasks(
            code =>
            {
                var layer = sources.FirstOrDefault(source => allParts[code][source].Count > 0);
                return layer is null ? Array.Empty<Geometry>() : allParts[code][layer];
            },
            code => sources.FirstOrDefault(source => allParts[code][source].Count > 0));
        var noPostalMasks = BuildMasks(
            code => noPostalParts[code],
            _ => null);
        var canonicalCandidateMasks = new Dictionary<string, Geometry>(noPostalMasks, StringComparer.OrdinalIgnoreCase);
        if (canonicalCandidateMasks.TryGetValue("RU", out var russia) &&
            canonicalCandidateMasks.TryGetValue("XC", out var crimea))
            canonicalCandidateMasks["RU"] = Difference(russia, crimea);

        // Reapply the existing, explicitly enumerated GeoNames island patches to each
        // experimental copy so city coverage is compared on equal terms.
        string TerritoryCode(City city) => territoryByCityId[city.Id];
        foreach (var masks in new[] { currentMasks, firstResolvedMasks, noPostalMasks, canonicalCandidateMasks })
            await ApplyMissingIslandPatchesAsync(http, masks, cities, TerritoryCode);
        Console.WriteLine(
            $"Territory provenance: 243-mask variants and existing island patches ready, " +
            $"{sourceRead.Elapsed.TotalSeconds:F1}s after source-read start.");

        var exclusiveCandidateMasks = new Dictionary<string, Geometry>(
            canonicalCandidateMasks.ToDictionary(pair => pair.Key, pair => pair.Value.Copy(), StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        var exclusiveTerritoryCorrectionDetails = new List<object>();
        var exclusiveTerritoryCorrectionPairs = new[]
        {
            (parentCode: "RS", separateCode: "XK", rationale: "XK is explicitly represented as an independent territoryCode in the living specification."),
            (parentCode: "NO", separateCode: "SJ", rationale: "SJ is a separate geographic territoryCode in the published graph."),
            (parentCode: "GB", separateCode: "SH", rationale: "SH is a separate geographic territoryCode in the published graph."),
            (parentCode: "GB", separateCode: "IO", rationale: "IO is a separate geographic territoryCode in the published graph.")
        };
        if (exclusiveOverlayOnly || phase13Qualification)
        {
            foreach (var correction in exclusiveTerritoryCorrectionPairs)
            {
                if (!exclusiveCandidateMasks.TryGetValue(correction.parentCode, out var parentMask) ||
                    !exclusiveCandidateMasks.TryGetValue(correction.separateCode, out var separateMask))
                    throw new InvalidOperationException(
                        $"Exclusive territory experiment requires masks {correction.parentCode} and {correction.separateCode}.");

                Geometry overlapBefore;
                try { overlapBefore = parentMask.Intersection(separateMask); }
                catch { overlapBefore = parentMask.Buffer(0).Intersection(separateMask.Buffer(0)); }
                var overlapAreaBeforeKm2 = GeometryAreaKm2(overlapBefore);
                var parentAreaBeforeKm2 = GeometryAreaKm2(parentMask);
                var correctedParent = Difference(parentMask, separateMask);
                if (correctedParent.IsEmpty || !correctedParent.IsValid)
                    throw new InvalidOperationException(
                        $"Exclusive territory correction {correction.parentCode}-{correction.separateCode} produced an empty or invalid parent mask.");
                exclusiveCandidateMasks[correction.parentCode] = correctedParent;

                Geometry overlapAfter;
                try { overlapAfter = correctedParent.Intersection(separateMask); }
                catch { overlapAfter = correctedParent.Buffer(0).Intersection(separateMask.Buffer(0)); }
                exclusiveTerritoryCorrectionDetails.Add(new
                {
                    parentTerritoryCode = correction.parentCode,
                    separatelyRepresentedTerritoryCode = correction.separateCode,
                    rationale = correction.rationale,
                    overlapAreaBeforeKm2,
                    removedAreaKm2 = Math.Max(0, parentAreaBeforeKm2 - GeometryAreaKm2(correctedParent)),
                    overlapAreaAfterKm2 = GeometryAreaKm2(overlapAfter),
                    parentAreaBeforeKm2,
                    parentAreaAfterKm2 = GeometryAreaKm2(correctedParent),
                    parentGeometryValid = correctedParent.IsValid,
                    appliedToPublishedGraph = false
                });
            }
        }

        var phase13TerritoryByCityId = new Dictionary<long, string>(territoryByCityId);
        var phase13OwnerCodeByCityId = new Dictionary<long, string>(ownerCodeByCityId);
        var abuMusaCorrectionDetails = new List<object>();
        if (phase13Qualification)
        {
            if (abuMusaGeometry is null || abuMusaFeatureIdentity is null)
                throw new InvalidOperationException("Phase 1.3 could not identify the Natural Earth Abu Musa I. disputed-area feature.");
            if (!exclusiveCandidateMasks.TryGetValue("AE", out var aeMask) ||
                !exclusiveCandidateMasks.TryGetValue("IR", out var iranMask))
                throw new InvalidOperationException("Phase 1.3 Abu Musa correction requires both AE and IR masks.");
            var sourceOverlap = aeMask.Intersection(iranMask);
            var overlapOutsideAbuMusa = Difference(sourceOverlap, abuMusaGeometry);
            var unexpectedOverlapAreaKm2 = GeometryAreaKm2(overlapOutsideAbuMusa);
            if (unexpectedOverlapAreaKm2 > 0.01)
                throw new InvalidOperationException($"AE–IR overlap exceeds the Abu Musa source geometry by {unexpectedOverlapAreaKm2:F4} km²; no automatic split applied.");

            var movedIsland = Intersection(Union(new[] { aeMask, iranMask }), abuMusaGeometry);
            if (movedIsland.IsEmpty || !movedIsland.IsValid)
                throw new InvalidOperationException("Phase 1.3 Abu Musa source geometry does not overlap the AE/IR masks as expected.");
            var islandRemainderAreaKm2 = GeometryAreaKm2(Difference(abuMusaGeometry, movedIsland));
            if (islandRemainderAreaKm2 > 0.01)
                throw new InvalidOperationException($"Phase 1.3 Abu Musa Natural Earth geometry is not fully represented by AE/IR masks; {islandRemainderAreaKm2:F4} km² remain outside, so no artificial extension was applied.");
            var overlapBeforeKm2 = GeometryAreaKm2(sourceOverlap);
            var removedFromAeKm2 = GeometryAreaKm2(Intersection(aeMask, movedIsland));
            var addedToIranKm2 = GeometryAreaKm2(Difference(movedIsland, iranMask));
            exclusiveCandidateMasks["AE"] = Difference(aeMask, movedIsland);
            exclusiveCandidateMasks["IR"] = Union(new[] { iranMask, movedIsland });
            var overlapAfter = exclusiveCandidateMasks["AE"].Intersection(exclusiveCandidateMasks["IR"]);
            var abuMusaCityId = 400747L;
            if (!phase13TerritoryByCityId.TryGetValue(abuMusaCityId, out var previousTerritory) ||
                !phase13OwnerCodeByCityId.TryGetValue(abuMusaCityId, out var previousOwner))
                throw new InvalidOperationException("GeoNames city 400747 (Abū Mūsá) is missing from the published graph.");
            var city = cities.Single(item => item.Id == abuMusaCityId);
            var correctedPoint = GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat));
            phase13TerritoryByCityId[abuMusaCityId] = "IR";
            // Hold the political owner constant for this geometry-only experiment; its meaning is an explicit human-review item.
            phase13OwnerCodeByCityId[abuMusaCityId] = previousOwner;
            abuMusaCorrectionDetails.Add(new
            {
                feature = abuMusaFeatureIdentity,
                policy = "experimental-only: assign the island geometry to effective-administration territory IR; preserve current ownerCode AE to keep territorial geography distinct from political ownership pending Jérôme's decision",
                territoryCodeBefore = previousTerritory,
                territoryCodeAfter = phase13TerritoryByCityId[abuMusaCityId],
                ownerCodeBefore = previousOwner,
                ownerCodeAfter = phase13OwnerCodeByCityId[abuMusaCityId],
                city = new { id = city.Id, city.Name, city.Lat, city.Lon, city.Population },
                citySeedCoveredByIranAfter = exclusiveCandidateMasks["IR"].Covers(correctedPoint),
                overlapBeforeKm2,
                overlapAreaOutsideAbuMusaKm2 = unexpectedOverlapAreaKm2,
                areaRemovedFromAeKm2 = removedFromAeKm2,
                areaAddedToIranKm2 = addedToIranKm2,
                overlapAfterKm2 = GeometryAreaKm2(overlapAfter),
                sourceGeometryAreaKm2 = GeometryAreaKm2(abuMusaGeometry),
                sourceGeometryUnrepresentedAreaKm2 = islandRemainderAreaKm2,
                appliedToPublishedGraph = false,
                requiresHumanApproval = true
            });
        }

        object? publishedCellComponentAudit = null;

        object MaskSummary(string variant, IReadOnlyDictionary<string, Geometry> masks, bool persistPairProgress = false)
        {
            var summaryStarted = Stopwatch.StartNew();
            var territoryMetrics = new List<object>();
            var uncoveredSeeds = new List<object>();
            var missingCodes = wanted.Where(code => !masks.ContainsKey(code) || masks[code].IsEmpty).OrderBy(code => code).ToArray();
            var invalidCodes = new List<string>();
            var components = 0;
            var holes = 0;
            var areaSum = 0.0;
            var processedTerritories = 0;
            foreach (var code in wanted.OrderBy(value => value, StringComparer.Ordinal))
            {
                processedTerritories++;
                if (!masks.TryGetValue(code, out var mask)) continue;
                var polygons = new List<Polygon>();
                CollectPolygonParts(mask, polygons);
                components += polygons.Count;
                holes += polygons.Sum(polygon => polygon.NumInteriorRings);
                areaSum += GeometryAreaKm2(mask);
                if (!mask.IsValid) invalidCodes.Add(code);

                var missingCityIds = new List<long>();
                foreach (var cell in cells)
                {
                    if (!string.Equals(territoryByCityId[cell.GetProperty("id").GetInt64()], code, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var point = GeometryFactory.CreatePoint(new Coordinate(
                        cell.GetProperty("lon").GetDouble(), cell.GetProperty("lat").GetDouble()));
                    if (mask.Covers(point)) continue;
                    var id = cell.GetProperty("id").GetInt64();
                    missingCityIds.Add(id);
                    uncoveredSeeds.Add(new
                    {
                        id,
                        name = cell.GetProperty("name").GetString(),
                        territoryCode = code,
                        lon = point.X,
                        lat = point.Y,
                        distanceDegrees = mask.IsEmpty ? double.PositiveInfinity : mask.Distance(point)
                    });
                }

                var envelope = mask.EnvelopeInternal;
                territoryMetrics.Add(new
                {
                    territoryCode = code,
                    areaKm2 = GeometryAreaKm2(mask),
                    componentCount = polygons.Count,
                    holeCount = polygons.Sum(polygon => polygon.NumInteriorRings),
                    valid = mask.IsValid,
                    firstResolvedLayer = code == "XC" ? "disputed-areas override" :
                        code == "EH" ? "disputed-areas union override" :
                        sources.FirstOrDefault(source => allParts[code][source].Count > 0),
                    uncoveredCitySeedCount = missingCityIds.Count,
                    uncoveredCitySeedIds = missingCityIds,
                    bounds = mask.IsEmpty ? null : new
                    {
                        minX = envelope.MinX, minY = envelope.MinY, maxX = envelope.MaxX, maxY = envelope.MaxY
                    }
                });
                if (phase13Qualification && processedTerritories % 25 == 0)
                {
                    Console.WriteLine($"Phase 1.3: {variant} mask seed audit {processedTerritories}/{wanted.Count}; " +
                        $"elapsed={total.Elapsed.TotalMinutes:F1} min, working-set={Process.GetCurrentProcess().WorkingSet64:N0} bytes.");
                    AtomicWriteCheckpoint(Path.Combine(outDir, "global-frontier-phase13-checkpoint.json"),
                        JsonSerializer.Serialize(new
                        {
                            schema = "world-conquest.phase13-checkpoint.v1", status = "running",
                            stage = "source-mask-city-seed-audit", variant,
                            completedTerritories = processedTerritories, totalTerritories = wanted.Count,
                            elapsedMilliseconds = total.ElapsedMilliseconds,
                            stageElapsedMilliseconds = summaryStarted.ElapsedMilliseconds,
                            processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
                        }));
                    if (total.Elapsed > TimeSpan.FromMinutes(19))
                        throw new TimeoutException($"Phase 1.3 time budget reached during {variant} mask seed audit; checkpoint saved.");
                }
            }

            var overlaps = new List<object>();
            var exactAdjacencies = new List<string>();
            var toleranceOnlyAdjacencies = new List<string>();
            var codes = masks.Keys.OrderBy(code => code, StringComparer.Ordinal).ToArray();
            var pairTopology = Stopwatch.StartNew();
            Console.WriteLine($"Territory provenance: {variant} pair topology audit started for {codes.Length} masks.");
            for (var i = 0; i < codes.Length; i++)
            {
                if (i > 0 && i % 20 == 0)
                {
                    Console.WriteLine($"Territory provenance: {variant} pair topology {i}/{codes.Length}; " +
                        $"{pairTopology.Elapsed.TotalSeconds:F1}s.");
                    if (persistPairProgress)
                    {
                        var checkpoint = new
                        {
                            schemaVersion = 1, status = "checkpoint", variant,
                            experimentalOnly = true, publishedGraphModified = false,
                            stage = "source-mask-pair-topology",
                            publishedCellComponentAudit,
                            completedOuterTerritoryPairs = i, totalTerritories = codes.Length,
                            elapsedMilliseconds = summaryStarted.ElapsedMilliseconds,
                            pairTopologyMilliseconds = pairTopology.ElapsedMilliseconds,
                            processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
                        };
                        AtomicWriteCheckpoint(Path.Combine(outDir, "global-frontier-territory-source-provenance.json"),
                            JsonSerializer.Serialize(checkpoint, new JsonSerializerOptions { WriteIndented = true }));
                    }
                    if (phase13Qualification && total.Elapsed > TimeSpan.FromMinutes(19))
                    {
                        AtomicWriteCheckpoint(Path.Combine(outDir, "global-frontier-phase13-checkpoint.json"),
                            JsonSerializer.Serialize(new
                            {
                                schema = "world-conquest.phase13-checkpoint.v1", status = "running",
                                stage = "source-mask-pair-topology", variant,
                                completedOuterTerritoryPairs = i, totalTerritories = codes.Length,
                                elapsedMilliseconds = total.ElapsedMilliseconds,
                                stageElapsedMilliseconds = pairTopology.ElapsedMilliseconds,
                                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
                            }));
                        throw new TimeoutException($"Phase 1.3 time budget reached during {variant} pair topology; checkpoint saved.");
                    }
                }
                var a = masks[codes[i]];
                if (a.IsEmpty) continue;
                for (var j = i + 1; j < codes.Length; j++)
                {
                    var b = masks[codes[j]];
                    if (b.IsEmpty || !a.EnvelopeInternal.Intersects(b.EnvelopeInternal)) continue;

                    Geometry overlap;
                    try { overlap = a.Intersection(b); }
                    catch { overlap = a.Buffer(0).Intersection(b.Buffer(0)); }
                    if (!overlap.IsEmpty && overlap.Area > 0)
                    {
                        var envelope = overlap.EnvelopeInternal;
                        overlaps.Add(new
                        {
                            a = codes[i],
                            b = codes[j],
                            areaKm2 = GeometryAreaKm2(overlap),
                            areaDegrees2 = overlap.Area,
                            bounds = new
                            {
                                minX = envelope.MinX, minY = envelope.MinY, maxX = envelope.MaxX, maxY = envelope.MaxY
                            },
                            centroid = overlap.Centroid.IsEmpty
                                ? null
                                : new[] { overlap.Centroid.X, overlap.Centroid.Y }
                        });
                    }

                    var pairKey = codes[i] + "-" + codes[j];
                    try
                    {
                        var exactBoundary = a.Boundary.Intersection(b.Boundary);
                        if (!exactBoundary.IsEmpty && exactBoundary.Length > adjacencyLengthFloorDegrees)
                            exactAdjacencies.Add(pairKey);
                        else if (ShareBoundarySegment(a, b))
                            toleranceOnlyAdjacencies.Add(pairKey);
                    }
                    catch
                    {
                        if (ShareBoundarySegment(a, b))
                            toleranceOnlyAdjacencies.Add(pairKey);
                    }
                }
            }

            var pairTopologyMilliseconds = pairTopology.ElapsedMilliseconds;
            Console.WriteLine($"Territory provenance: {variant} pair topology completed in " +
                $"{pairTopologyMilliseconds / 1000.0:F1}s; {overlaps.Count} overlaps, " +
                $"{exactAdjacencies.Count} exact adjacencies.");
            overlaps.Sort((left, right) =>
            {
                var leftArea = (double)left.GetType().GetProperty("areaKm2")!.GetValue(left)!;
                var rightArea = (double)right.GetType().GetProperty("areaKm2")!.GetValue(right)!;
                return rightArea.CompareTo(leftArea);
            });
            var worldUnion = Union(masks.Values);
            var worldPolygons = new List<Polygon>();
            CollectPolygonParts(worldUnion, worldPolygons);

            var changesVsCurrent = new List<object>();
            if (!ReferenceEquals(masks, currentMasks))
            {
                foreach (var code in wanted.OrderBy(value => value, StringComparer.Ordinal))
                {
                    var source = currentMasks[code];
                    var rebuilt = masks[code];
                    var gained = Difference(rebuilt, source);
                    var lost = Difference(source, rebuilt);
                    var gainedArea = GeometryAreaKm2(gained);
                    var lostArea = GeometryAreaKm2(lost);
                    if (gainedArea <= areaReportFloorKm2 && lostArea <= areaReportFloorKm2 &&
                        rebuilt.NumGeometries == source.NumGeometries &&
                        rebuilt.NumPoints == source.NumPoints)
                        continue;

                    object? Bounds(Geometry geometry)
                    {
                        if (geometry.IsEmpty) return null;
                        var bounds = geometry.EnvelopeInternal;
                        return new
                        {
                            minX = bounds.MinX, minY = bounds.MinY, maxX = bounds.MaxX, maxY = bounds.MaxY
                        };
                    }

                    var rebuiltParts = new List<Polygon>();
                    CollectPolygonParts(rebuilt, rebuiltParts);
                    changesVsCurrent.Add(new
                    {
                        territoryCode = code,
                        gainedAreaKm2 = gainedArea,
                        lostAreaKm2 = lostArea,
                        netAreaDeltaKm2 = GeometryAreaKm2(rebuilt) - GeometryAreaKm2(source),
                        sourceComponents = CountPolygonParts(source),
                        rebuiltComponents = rebuiltParts.Count,
                        gainedBounds = Bounds(gained),
                        lostBounds = Bounds(lost)
                    });
                }
            }

            return new
            {
                variant,
                territoryCount = masks.Count,
                emptyTerritoryCount = missingCodes.Length,
                emptyTerritoryCodes = missingCodes,
                invalidTerritoryCodes = invalidCodes,
                sourceMaskComponents = components,
                sourceMaskInteriorRings = holes,
                sourceMaskAreaSumKm2 = areaSum,
                sourceMaskUnionAreaKm2 = GeometryAreaKm2(worldUnion),
                sourceMaskOverlapExcessAreaKm2 = areaSum - GeometryAreaKm2(worldUnion),
                pairwiseOverlapAreaSumKm2 = overlaps.Sum(item =>
                    (double)item.GetType().GetProperty("areaKm2")!.GetValue(item)!),
                overlapPairCount = overlaps.Count,
                overlaps,
                exactAdjacencyCount = exactAdjacencies.Count,
                exactAdjacencies,
                toleranceOnlyAdjacencyCount = toleranceOnlyAdjacencies.Count,
                toleranceOnlyAdjacencies,
                unionComponentCount = worldPolygons.Count,
                unionInteriorRingCount = worldPolygons.Sum(polygon => polygon.NumInteriorRings),
                uncoveredCitySeedCount = uncoveredSeeds.Count,
                uncoveredCitySeeds = uncoveredSeeds,
                territoryMetrics,
                changesVsCurrentMergeAll = changesVsCurrent,
                pairTopologyMilliseconds,
                elapsedMilliseconds = summaryStarted.ElapsedMilliseconds
            };
        }

        if (adjacencyDeltaOnly)
        {
            if (!exclusiveOverlayOnly)
                throw new InvalidOperationException("Adjacency delta audit requires the experimental exclusivity overlay.");

            var baselineSummary = MaskSummary(
                "no-POSTAL-plus-Crimea-exclusive-from-RU", canonicalCandidateMasks, persistPairProgress: true);
            var correctedSummary = MaskSummary(
                "no-POSTAL-Crimea-plus-separate-territory-exclusivity", exclusiveCandidateMasks, persistPairProgress: true);
            long[] SeedsOutside(IReadOnlyDictionary<string, Geometry> masks) =>
                cities.Where(city =>
                {
                    var code = territoryByCityId[city.Id];
                    return !masks.TryGetValue(code, out var mask) ||
                        !mask.Covers(GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat)));
                }).Select(city => city.Id).OrderBy(id => id).ToArray();
            var baselineUncoveredSeeds = SeedsOutside(canonicalCandidateMasks);
            var correctedUncoveredSeeds = SeedsOutside(exclusiveCandidateMasks);

            object? SummaryValue(object summary, string name) =>
                summary.GetType().GetProperty(name)?.GetValue(summary);
            string[] Adjacencies(object summary) =>
                (SummaryValue(summary, "exactAdjacencies") as IEnumerable<string> ?? Array.Empty<string>())
                    .OrderBy(value => value, StringComparer.Ordinal).ToArray();

            var baselineAdjacencies = Adjacencies(baselineSummary);
            var correctedAdjacencies = Adjacencies(correctedSummary);
            var lostAdjacencies = baselineAdjacencies.Except(correctedAdjacencies, StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal).ToArray();
            var addedAdjacencies = correctedAdjacencies.Except(baselineAdjacencies, StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal).ToArray();
            var adjacencyDeltaReport = new
            {
                schemaVersion = 1,
                generatedAtUtc = DateTime.UtcNow,
                experimentMode = "exclusive-territory-adjacency-delta-only",
                experimentalOnly = true,
                publishedGraphModified = false,
                reconstructionExecuted = false,
                parentRunId = 48908897465L,
                parentArtifactId = 16587773230L,
                sourceGraphSha256,
                sourceHashes,
                maskCorrections = exclusiveTerritoryCorrectionDetails,
                citySeedCoverage = new
                {
                    baselineCount = baselineUncoveredSeeds.Length,
                    correctedCount = correctedUncoveredSeeds.Length,
                    addedIds = correctedUncoveredSeeds.Except(baselineUncoveredSeeds).OrderBy(id => id).ToArray(),
                    resolvedIds = baselineUncoveredSeeds.Except(correctedUncoveredSeeds).OrderBy(id => id).ToArray()
                },
                baseline = baselineSummary,
                corrected = correctedSummary,
                adjacencyDelta = new
                {
                    baselineCount = baselineAdjacencies.Length,
                    correctedCount = correctedAdjacencies.Length,
                    lost = lostAdjacencies,
                    added = addedAdjacencies
                },
                sourceReadMilliseconds = sourceRead.ElapsedMilliseconds,
                elapsedSeconds = total.Elapsed.TotalSeconds,
                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
            };
            Directory.CreateDirectory(outDir);
            var adjacencyDeltaOutputPath = Path.Combine(outDir, "global-frontier-territory-source-provenance.json");
            AtomicWriteCheckpoint(adjacencyDeltaOutputPath,
                JsonSerializer.Serialize(adjacencyDeltaReport, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine(
                $"Territory adjacency delta audit saved: {adjacencyDeltaOutputPath}; " +
                $"{baselineAdjacencies.Length}->{correctedAdjacencies.Length}, " +
                $"{lostAdjacencies.Length} lost, {addedAdjacencies.Length} added, " +
                $"{total.Elapsed.TotalSeconds:F1}s.");
            return;
        }

        var cellComponentAuditWatch = Stopwatch.StartNew();
        var componentsNotFullyCovered = new List<object>();
        var invalidCellGeometries = new List<object>();
        var preparedCandidateMasks = canonicalCandidateMasks.ToDictionary(
            item => item.Key,
            item => NetTopologySuite.Geometries.Prepared.PreparedGeometryFactory.Prepare(item.Value),
            StringComparer.OrdinalIgnoreCase);
        var candidateMaskIndex = new NetTopologySuite.Index.Strtree.STRtree<string>();
        foreach (var item in canonicalCandidateMasks)
            candidateMaskIndex.Insert(item.Value.EnvelopeInternal, item.Key);
        candidateMaskIndex.Build();
        var cellPolygonComponentCount = 0;
        var cellInteriorRingCount = 0;
        var componentNotFullyCoveredCount = 0;
        var componentsWhollyCoveredByOtherTerritory = 0;
        var outsideExpectedMaskAreaKm2 = 0.0;
        Console.WriteLine($"Published-cell component geography audit started for {cells.Length:N0} cells.");
        AtomicWriteCheckpoint(Path.Combine(outDir, "global-frontier-territory-source-provenance.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1, status = "checkpoint", experimentalOnly = true,
                publishedGraphModified = false, stage = "published-cell-component-audit",
                completedCells = 0, totalCells = cells.Length,
                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
            }, new JsonSerializerOptions { WriteIndented = true }));
        for (var cellIndex = 0; cellIndex < cells.Length; cellIndex++)
        {
            if (cellIndex > 0 && cellIndex % 500 == 0)
            {
                Console.WriteLine($"Published-cell component audit {cellIndex}/{cells.Length}; " +
                    $"{cellComponentAuditWatch.Elapsed.TotalSeconds:F1}s, " +
                    $"{componentNotFullyCoveredCount} components not fully covered by masks.");
                var checkpoint = new
                {
                    schemaVersion = 1, status = "checkpoint", experimentalOnly = true,
                    publishedGraphModified = false, stage = "published-cell-component-audit",
                    completedCells = cellIndex, totalCells = cells.Length,
                    cellPolygonComponentCount, cellInteriorRingCount,
                    invalidCellGeometryCount = invalidCellGeometries.Count,
                    componentNotFullyCoveredCount, componentsWhollyCoveredByOtherTerritory,
                    outsideExpectedMaskAreaKm2,
                    largestCoverageResidualComponents = componentsNotFullyCovered.OrderByDescending(item =>
                        (double?)item.GetType().GetProperty("outsideExpectedMaskAreaKm2")?.GetValue(item) ?? 0)
                        .Take(50).ToArray(),
                    processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
                };
                AtomicWriteCheckpoint(Path.Combine(outDir, "global-frontier-territory-source-provenance.json"),
                    JsonSerializer.Serialize(checkpoint, new JsonSerializerOptions { WriteIndented = true }));
            }

            var cell = cells[cellIndex];
            var cellId = cell.GetProperty("id").GetInt64();
            var territoryCode = territoryByCityId.GetValueOrDefault(cellId, "");
            var ownerCode = cell.TryGetProperty("ownerCode", out var ownerValue) ? ownerValue.GetString() : null;
            var parsedGeometry = ParseGeoJsonGeometry(cell.GetProperty("geometry"));
            if (parsedGeometry is null || parsedGeometry.IsEmpty)
            {
                invalidCellGeometries.Add(new
                {
                    id = cellId, name = cell.GetProperty("name").GetString(),
                    territoryCode, ownerCode, empty = parsedGeometry?.IsEmpty ?? true,
                    valid = parsedGeometry?.IsValid ?? false,
                    reason = parsedGeometry is null ? "unsupported-or-unparseable-geometry" : "empty-geometry",
                    componentCount = 0, interiorRingCount = 0
                });
                continue;
            }

            var components = new List<Polygon>();
            CollectPolygonParts(parsedGeometry, components);
            cellPolygonComponentCount += components.Count;
            cellInteriorRingCount += components.Sum(component => component.NumInteriorRings);
            if (!parsedGeometry.IsValid || !preparedCandidateMasks.ContainsKey(territoryCode))
            {
                invalidCellGeometries.Add(new
                {
                    id = cellId, name = cell.GetProperty("name").GetString(),
                    territoryCode, ownerCode, empty = false, valid = parsedGeometry.IsValid,
                    reason = !preparedCandidateMasks.ContainsKey(territoryCode)
                        ? "missing-candidate-territory-mask" : "invalid-geometry",
                    componentCount = components.Count,
                    interiorRingCount = components.Sum(component => component.NumInteriorRings)
                });
                continue;
            }
            for (var componentIndex = 0; componentIndex < components.Count; componentIndex++)
            {
                var component = components[componentIndex];
                var expectedMask = canonicalCandidateMasks[territoryCode];
                if (preparedCandidateMasks[territoryCode].Covers(component)) continue;

                componentNotFullyCoveredCount++;
                var componentAreaKm2 = GeometryAreaKm2(component);
                double? outsideAreaKm2 = null;
                string? differenceError = null;
                try
                {
                    outsideAreaKm2 = GeometryAreaKm2(Difference(component, expectedMask));
                    outsideExpectedMaskAreaKm2 += outsideAreaKm2.Value;
                }
                catch (Exception error) { differenceError = error.Message; }

                var componentPoint = component.PointOnSurface;
                var pointCandidates = candidateMaskIndex.Query(componentPoint.EnvelopeInternal)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var pointCoveringTerritories = pointCandidates
                    .Where(code => !string.Equals(code, territoryCode, StringComparison.OrdinalIgnoreCase) &&
                        preparedCandidateMasks[code].Covers(componentPoint))
                    .OrderBy(code => code, StringComparer.Ordinal).ToArray();
                var wholeComponentCoveringTerritories = pointCandidates
                    .Where(code => !string.Equals(code, territoryCode, StringComparison.OrdinalIgnoreCase) &&
                        preparedCandidateMasks[code].Covers(component))
                    .OrderBy(code => code, StringComparer.Ordinal).ToArray();
                if (wholeComponentCoveringTerritories.Length > 0)
                    componentsWhollyCoveredByOtherTerritory++;

                var bounds = component.EnvelopeInternal;
                componentsNotFullyCovered.Add(new
                {
                    id = cellId,
                    name = cell.GetProperty("name").GetString(),
                    territoryCode,
                    ownerCode,
                    componentIndex,
                    componentAreaKm2,
                    outsideExpectedMaskAreaKm2 = outsideAreaKm2,
                    outsideExpectedMaskFraction = outsideAreaKm2 is null || componentAreaKm2 <= 0
                        ? (double?)null : outsideAreaKm2.Value / componentAreaKm2,
                    candidateTerritoryMasksCoveringPoint = pointCoveringTerritories,
                    candidateTerritoryMasksCoveringWholeComponent = wholeComponentCoveringTerritories,
                    bounds = new { minX = bounds.MinX, minY = bounds.MinY, maxX = bounds.MaxX, maxY = bounds.MaxY },
                    differenceError
                });
            }
        }
        publishedCellComponentAudit = new
        {
            status = "completed",
            scope = "All serialized cells were parsed; valid Polygon and MultiPolygon components were checked against experimental candidate masks, while invalid or unverifiable cells were listed separately.",
            publishedGraphModified = false,
            cellCount = cells.Length,
            unverifiableOrInvalidCellGeometryCount = invalidCellGeometries.Count,
            invalidOrEmptyCellGeometries = invalidCellGeometries,
            cellPolygonComponentCount,
            cellInteriorRingCount,
            componentNotFullyCoveredCount,
            componentsWhollyCoveredByOtherTerritory,
            outsideExpectedMaskAreaKm2,
            componentsNotFullyCovered = componentsNotFullyCovered.OrderByDescending(item =>
                (double?)item.GetType().GetProperty("outsideExpectedMaskAreaKm2")?.GetValue(item) ?? 0).ToArray(),
            elapsedMilliseconds = cellComponentAuditWatch.ElapsedMilliseconds,
            processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
        };
        AtomicWriteCheckpoint(Path.Combine(outDir, "global-frontier-territory-source-provenance.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1, status = "checkpoint", experimentalOnly = true,
                publishedGraphModified = false, stage = "published-cell-component-audit-complete",
                publishedCellComponentAudit
            }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Published-cell component geography audit completed in " +
            $"{cellComponentAuditWatch.Elapsed.TotalSeconds:F1}s; {cellPolygonComponentCount:N0} components, " +
            $"{componentNotFullyCoveredCount:N0} not fully covered by their candidate territory mask, " +
            $"{invalidCellGeometries.Count:N0} invalid/empty cells.");

        var variantsStarted = Stopwatch.StartNew();
        object variants;
        object? candidateVariantSummary;
        var runFullVariantAudit = !exclusiveOverlayOnly && string.Equals(
            Environment.GetEnvironmentVariable("WORLD_CONQUEST_RUN_FULL_TERRITORY_VARIANTS"),
            "1", StringComparison.Ordinal);
        if (runFullVariantAudit)
        {
            var fullVariants = new[]
            {
                MaskSummary("current-merge-all-layers", currentMasks),
                MaskSummary("historical-first-resolved-layer", firstResolvedMasks),
                MaskSummary("merge-all-without-POSTAL-fallback", noPostalMasks),
                MaskSummary("no-POSTAL-plus-Crimea-exclusive-from-RU", canonicalCandidateMasks, persistPairProgress: true)
            };
            variants = fullVariants;
            candidateVariantSummary = fullVariants[3];
            Console.WriteLine("Territory provenance: full four-variant comparison completed in " +
                variantsStarted.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + "s.");
        }
        else
        {
            candidateVariantSummary = null!;
            variants = new
            {
                recomputed = false,
                reason = "The four mask-variant comparisons are reused from the immediately preceding successful provenance run; candidate topology is independently recomputed by the B network audit below.",
                referenceRunId = 48898351987L,
                referenceArtifactId = 16584585812L,
                referenceFile = "global-frontier-territory-source-provenance.json",
                candidateVariantRecomputed = false
            };
            Console.WriteLine("Territory provenance: reusing the completed four-variant comparison; candidate B recomputes its source topology.");
        }

        var focusedCandidateNetworkAudits = new List<object>();
        var focusedNetworkCases = phase13Qualification
            ? new (string name, string[] codes)[]
            {
                ("serbia-kosovo-exclusive", new[] { "RS", "XK" }),
                ("norway-svalbard-exclusive", new[] { "NO", "SJ" }),
                ("british-overseas-exclusive", new[] { "GB", "SH", "IO" }),
                ("sierra-leone-somalia", new[] { "SL", "SO" }),
                ("korea-russia-crimea", new[] { "KR", "RU", "XC" }),
                ("cameroon-douala", new[] { "CM", "NG", "GQ", "TD", "CF", "CG", "GA" }),
                ("abu-musa-uae-iran", new[] { "AE", "IR" })
            }
            : exclusiveOverlayOnly
            ? new (string name, string[] codes)[]
            {
                ("serbia-kosovo-exclusive", new[] { "RS", "XK" }),
                ("norway-svalbard-exclusive", new[] { "NO", "SJ" }),
                ("british-overseas-exclusive", new[] { "GB", "SH", "IO" }),
                ("unresolved-uae-iran-overlap", new[] { "AE", "IR" })
            }
            : new (string name, string[] codes)[]
            {
                ("sierra-leone-somalia", new[] { "SL", "SO" }),
                ("korea-russia-crimea", new[] { "KR", "RU", "XC" }),
                ("cameroon-douala", new[] { "CM", "NG", "GQ", "TD", "CF", "CG", "GA" })
            };
        var activeCandidateMasks = phase13Qualification || exclusiveOverlayOnly
            ? exclusiveCandidateMasks
            : canonicalCandidateMasks;
        var activeTerritoryByCityId = phase13Qualification ? phase13TerritoryByCityId : territoryByCityId;
        var activeOwnerCodeByCityId = phase13Qualification ? phase13OwnerCodeByCityId : ownerCodeByCityId;
        var activeOwnerCodesByTerritory = activeTerritoryByCityId
            .GroupBy(item => item.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key,
                group => group.Select(item => activeOwnerCodeByCityId.TryGetValue(item.Key, out var owner)
                        ? owner : item.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        long[] UncoveredSeedIds(IReadOnlyDictionary<string, Geometry> masks) =>
            cities.Where(city =>
            {
                var code = activeTerritoryByCityId[city.Id];
                return !masks.TryGetValue(code, out var mask) ||
                    !mask.Covers(GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat)));
            }).Select(city => city.Id).OrderBy(id => id).ToArray();
        var baseCandidateUncoveredSeedIds = exclusiveOverlayOnly || phase13Qualification
            ? UncoveredSeedIds(canonicalCandidateMasks)
            : Array.Empty<long>();
        var activeCandidateUncoveredSeedIds = exclusiveOverlayOnly || phase13Qualification
            ? UncoveredSeedIds(exclusiveCandidateMasks)
            : Array.Empty<long>();
        var addedUncoveredSeedIds = activeCandidateUncoveredSeedIds.Except(baseCandidateUncoveredSeedIds).ToArray();
        var resolvedUncoveredSeedIds = baseCandidateUncoveredSeedIds.Except(activeCandidateUncoveredSeedIds).ToArray();
        bool CandidateNetworkAuditPassed(object audit)
        {
            object? Read(string name) => audit.GetType().GetProperty(name)?.GetValue(audit);
            bool EmptyArray(string name) => Read(name) is Array values && values.Length == 0;
            bool ZeroInt(string name) => Read(name) is not null &&
                Convert.ToInt32(Read(name), CultureInfo.InvariantCulture) == 0;
            bool ZeroDouble(string name) => Read(name) is not null &&
                Convert.ToDouble(Read(name), CultureInfo.InvariantCulture) == 0.0;
            bool AllTerritoriesTopologicallyEqual() =>
                Read("territories") is IEnumerable<object> values &&
                values.All(value => value.GetType().GetProperty("topologicallyEqual")?.GetValue(value) is true);

            return string.Equals(Read("status") as string, "completed", StringComparison.Ordinal) &&
                Read("nodedGeometryValid") is true &&
                EmptyArray("missingTerritories") && EmptyArray("invalidTerritories") &&
                EmptyArray("lostAdjacencies") && EmptyArray("addedAdjacencies") &&
                ZeroInt("invalidFaceCount") && ZeroInt("dangleCount") && ZeroInt("cutEdgeCount") &&
                ZeroInt("invalidRingCount") && ZeroInt("unassignedFaceCount") &&
                ZeroDouble("totalTerritoryGainedAreaKm2") && ZeroDouble("totalTerritoryLostAreaKm2") &&
                ZeroDouble("gainedWorldCoverageKm2") && ZeroDouble("lostWorldCoverageKm2") &&
                ZeroDouble("coastlineSymmetricDifferenceKm") &&
                Read("sourceOverlapPairCount") is not null &&
                Convert.ToInt32(Read("sourceOverlapPairCount"), CultureInfo.InvariantCulture) ==
                Convert.ToInt32(Read("reconstructedOverlapPairCount"), CultureInfo.InvariantCulture) &&
                AllTerritoriesTopologicallyEqual();
        }

        Phase13InspectionContext? phase13Context = phase13Qualification
            ? new Phase13InspectionContext(
                canonicalCandidateMasks,
                sourceHashes,
                regionalIslandFeatureAudit,
                sourceCellEdges,
                publishedTerritoryAdjacencies,
                "no-POSTAL + Crimea exclusive from RU + RS/XK, NO/SJ, GB/SH, GB/IO exclusive + Abu Musa to IR (experimental)",
                exclusiveTerritoryCorrectionDetails,
                abuMusaCorrectionDetails)
            : null;

        foreach (var testCase in focusedNetworkCases)
        {
            var codes = testCase.codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var focusedMasks = activeCandidateMasks
                .Where(item => codes.Contains(item.Key))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
            var focusedCities = cities.Where(city =>
                activeTerritoryByCityId.TryGetValue(city.Id, out var territoryCode) && codes.Contains(territoryCode)).ToArray();
            var focusedOwnerCodes = activeOwnerCodesByTerritory
                .Where(item => codes.Contains(item.Key))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
            Console.WriteLine($"Candidate B focused case {testCase.name}: {focusedMasks.Count} masks, {focusedCities.Length} cells.");
            var focusedAudit = await ReconstructCandidateTerritoryNetworkAsync(
                outDir, focusedMasks, focusedCities, activeTerritoryByCityId, focusedOwnerCodes,
                candidateVariant: null, publishedCellComponentAudit: publishedCellComponentAudit,
                auditLabel: testCase.name, completedFocusedAudits: focusedCandidateNetworkAudits);
            focusedCandidateNetworkAudits.Add(focusedAudit);
            if (!CandidateNetworkAuditPassed(focusedAudit))
            {
                Console.WriteLine($"Candidate B focused case {testCase.name} failed its topology gate; skipping global candidate reconstruction.");
                break;
            }
        }

        object candidateNetworkReconstruction;
        if (focusedCandidateNetworkAudits.Count == focusedNetworkCases.Length &&
            focusedCandidateNetworkAudits.All(CandidateNetworkAuditPassed) &&
            (!(exclusiveOverlayOnly || phase13Qualification) || addedUncoveredSeedIds.Length == 0))
        {
            var networkVariant = phase13Qualification
                ? new
                {
                    variant = "no-POSTAL-Crimea-exclusive-separate-territories-Abu-Musa-IR-experimental",
                    parentVariant = "no-POSTAL-plus-Crimea-exclusive-from-RU",
                    parentRunId = 48908897465L,
                    parentArtifactId = 16587773230L,
                    exclusiveTerritoryCorrections = exclusiveTerritoryCorrectionDetails,
                    abuMusaCorrection = abuMusaCorrectionDetails,
                    baseUncoveredCitySeedCount = baseCandidateUncoveredSeedIds.Length,
                    correctedUncoveredCitySeedCount = activeCandidateUncoveredSeedIds.Length,
                    addedUncoveredCitySeedCount = addedUncoveredSeedIds.Length,
                    addedUncoveredCitySeedIds = addedUncoveredSeedIds,
                    resolvedUncoveredCitySeedCount = resolvedUncoveredSeedIds.Length,
                    resolvedUncoveredCitySeedIds = resolvedUncoveredSeedIds,
                    passedNewCitySeedCoverageGate = addedUncoveredSeedIds.Length == 0,
                    adoptionStatus = "experimental-only; requires Jérôme review"
                }
                : exclusiveOverlayOnly
                ? new
                {
                    variant = "no-POSTAL-Crimea-plus-separate-territory-exclusivity",
                    parentVariant = "no-POSTAL-plus-Crimea-exclusive-from-RU",
                    parentRunId = 48908897465L,
                    parentArtifactId = 16587773230L,
                    corrections = exclusiveTerritoryCorrectionDetails,
                    baseUncoveredCitySeedCount = baseCandidateUncoveredSeedIds.Length,
                    correctedUncoveredCitySeedCount = activeCandidateUncoveredSeedIds.Length,
                    addedUncoveredCitySeedCount = addedUncoveredSeedIds.Length,
                    addedUncoveredCitySeedIds = addedUncoveredSeedIds,
                    resolvedUncoveredCitySeedCount = resolvedUncoveredSeedIds.Length,
                    passedNewCitySeedCoverageGate = addedUncoveredSeedIds.Length == 0
                }
                : candidateVariantSummary;
            candidateNetworkReconstruction = await ReconstructCandidateTerritoryNetworkAsync(
                outDir, activeCandidateMasks, cities, activeTerritoryByCityId, activeOwnerCodesByTerritory,
                networkVariant, publishedCellComponentAudit,
                auditLabel: phase13Qualification ? "world-phase13-geographic-qualification" :
                    exclusiveOverlayOnly ? "world-separate-territory-exclusivity" : "world",
                completedFocusedAudits: focusedCandidateNetworkAudits,
                phase13Context: phase13Context,
                phase13OwnerCodeByCityId: phase13Qualification ? phase13OwnerCodeByCityId : null,
                phase13TotalTimer: phase13Qualification ? total : null);
        }
        else
        {
            candidateNetworkReconstruction = new
            {
                status = "skipped",
                reason = (exclusiveOverlayOnly || phase13Qualification) && addedUncoveredSeedIds.Length > 0
                    ? "The experimental exclusivity overlay places previously covered source-city seeds outside their territory masks; global B reconstruction is withheld pending geographic/code review."
                    : "At least one focused candidate-network case did not pass the topology gate.",
                publishedGraphModified = false
            };
        }

        var report = new
        {
            schemaVersion = 4,
            generatedAtUtc = DateTime.UtcNow,
            experimentMode = phase13Qualification ? "phase13-geographic-qualification" :
                exclusiveOverlayOnly ? "separate-territory-exclusivity-experiment" : "base-candidate-provenance-and-network",
            provenanceScope = "Natural Earth master files whose latest path commits at the audit date were 2022 commits; hashes are recorded for the fetched source bytes. Historical inputs were not pinned by the original generator.",
            historicalStaticSourceCommits = new
            {
                countriesIso = "9380cca83db5f9aef52d5e762765100745f84b27",
                mapUnits = "117488dc884bad03366ff727eca013e434615127",
                mapSubunits = "117488dc884bad03366ff727eca013e434615127",
                minorIslands = "117488dc884bad03366ff727eca013e434615127",
                disputedAreas = "117488dc884bad03366ff727eca013e434615127"
            },
            sourceUrls = sources.Select(file =>
                "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/" + file)
                .Append("https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/" + disputedFile),
            sourceHashes,
            sourceLayers = sources,
            cellCount = cells.Length,
            territoryCount = wanted.Count,
            areaMethod = "Spherical cylindrical equal-area ring integral; longitude is unwrapped at the antimeridian.",
            overlapDefinition = "Positive-area intersections only; exact boundary adjacencies require shared boundary length > 1e-6 degrees. Tolerance-only adjacencies use the existing 1e-5-degree boundary buffer predicate.",
            variants,
            publishedCellComponentAudit,
            focusedCandidateNetworkReconstructions = focusedCandidateNetworkAudits,
            exclusiveTerritoryOverlay = exclusiveOverlayOnly || phase13Qualification
                ? new
                {
                    parentVariant = "no-POSTAL-plus-Crimea-exclusive-from-RU",
                    parentRunId = 48908897465L,
                    parentArtifactId = 16587773230L,
                    corrections = exclusiveTerritoryCorrectionDetails,
                    baseUncoveredCitySeedCount = baseCandidateUncoveredSeedIds.Length,
                    correctedUncoveredCitySeedCount = activeCandidateUncoveredSeedIds.Length,
                    addedUncoveredCitySeedCount = addedUncoveredSeedIds.Length,
                    addedUncoveredCitySeedIds = addedUncoveredSeedIds,
                    resolvedUncoveredCitySeedCount = resolvedUncoveredSeedIds.Length,
                    resolvedUncoveredCitySeedIds = resolvedUncoveredSeedIds,
                    passedNewCitySeedCoverageGate = addedUncoveredSeedIds.Length == 0
                }
                : null,
            phase13Qualification = phase13Qualification ? new
            {
                experimentalOnly = true,
                publishedGraphModified = false,
                maskVariant = "no-POSTAL + Crimea exclusive from RU + RS/XK, NO/SJ, GB/SH, GB/IO exclusive + Abu Musa island geometry assigned to IR",
                exclusiveTerritoryCorrections = exclusiveTerritoryCorrectionDetails,
                abuMusaCorrection = abuMusaCorrectionDetails,
                territoryCodeResolution = new
                {
                    featureCodeFields = new[] { "ISO_A2", "ISO_A2_EH", "WB_A2" },
                    postalFallbackEnabled = false,
                    codePrecedence = "first nonempty approved code in ISO_A2, ISO_A2_EH, WB_A2 order; POSTAL is excluded",
                    explicitNonIsoMappings = new[]
                    {
                        new { naturalEarthAdm0A3 = "TWN", territoryCode = "TW" },
                        new { naturalEarthAdm0A3 = "KOS", territoryCode = "XK" }
                    },
                    explicitNameMappings = TerritoryNameAliases.Select(pair => new
                    {
                        territoryCode = pair.Key, acceptedNaturalEarthNames = pair.Value
                    }).ToArray(),
                    specialGeographicOverrides = new[]
                    {
                        new { sourceFeature = "Natural Earth disputed area named Crimea", territoryCode = "XC" },
                        new { sourceFeature = "Natural Earth disputed area for Western Sahara", territoryCode = "EH" }
                    },
                    namesRequireExplicitAlias = true
                },
                postalOnlyFeatureAudit,
                sourceHashes,
                regionalNaturalEarthFeatures = regionalIslandFeatureAudit,
                unresolvedProvenanceLimit = "Published graph archives predate the pinned source-hash audit; historical generator input bytes are not available in this repository, so the exact first release containing each source anomaly cannot be established from available artifacts."
            } : null,
            canonicalCandidateNetworkReconstruction = candidateNetworkReconstruction,
            matchedFocusedFeatures = targetFeatureAudit,
            sourceReadMilliseconds = sourceRead.ElapsedMilliseconds,
            variantAuditMilliseconds = runFullVariantAudit ? variantsStarted.ElapsedMilliseconds : 0,
            elapsedSeconds = total.Elapsed.TotalSeconds,
            processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
        };

        Directory.CreateDirectory(outDir);
        var outputPath = Path.Combine(outDir, "global-frontier-territory-source-provenance.json");
        AtomicWriteCheckpoint(outputPath,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(
            $"Territory provenance audit saved: {outputPath}; {targetFeatureAudit.Count} focused feature records, " +
            $"{total.Elapsed.TotalSeconds:F1}s, working set={Process.GetCurrentProcess().WorkingSet64:N0} bytes.");
    }

    static async Task<object> ReconstructCandidateTerritoryNetworkAsync(
        string outDir,
        IReadOnlyDictionary<string, Geometry> masks,
        IReadOnlyList<City> cities,
        IReadOnlyDictionary<long, string> territoryByCityId,
        IReadOnlyDictionary<string, string[]> ownerCodesByTerritory,
        object? candidateVariant,
        object? publishedCellComponentAudit,
        string auditLabel,
        List<object> completedFocusedAudits,
        Phase13InspectionContext? phase13Context = null,
        IReadOnlyDictionary<long, string>? phase13OwnerCodeByCityId = null,
        Stopwatch? phase13TotalTimer = null)
    {
        var total = Stopwatch.StartNew();
        var outputPath = Path.Combine(outDir, "global-frontier-territory-source-provenance.json");
        var stage = "candidate-mask-validation";
        Stopwatch? phase13ExportTimer = null;
        var candidateVariantName = candidateVariant?.GetType().GetProperty("variant")?.GetValue(candidateVariant) as string
            ?? "no-POSTAL-plus-Crimea-exclusive-from-RU";
        Directory.CreateDirectory(outDir);

        async Task SaveCheckpoint(string checkpointStage, object details)
        {
            var snapshot = new
            {
                schemaVersion = 1,
                status = checkpointStage == "completed" ? "completed" : checkpointStage == "failed" ? "failed" : "checkpoint",
                variant = candidateVariantName,
                auditLabel,
                experimentalOnly = true,
                publishedGraphModified = false,
                publishedCellComponentAudit,
                completedFocusedNetworkAudits = completedFocusedAudits,
                stage = checkpointStage,
                elapsedMilliseconds = total.ElapsedMilliseconds,
                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64,
                details
            };
            var temporaryPath = outputPath + ".tmp";
            await File.WriteAllTextAsync(temporaryPath,
                JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, outputPath, overwrite: true);
            Console.WriteLine($"Candidate B checkpoint: {checkpointStage}, elapsed={total.Elapsed.TotalSeconds:F1}s.");
            var budgetTimer = phase13Context is not null && phase13ExportTimer is not null
                ? phase13ExportTimer
                : phase13TotalTimer;
            if (budgetTimer is not null && budgetTimer.Elapsed > TimeSpan.FromMinutes(19))
                throw new TimeoutException($"Phase 1.3 time budget reached during candidate B {checkpointStage}; provenance checkpoint saved.");
        }

        Geometry CandidateUnion(IEnumerable<Geometry> geometries)
        {
            var parts = geometries.Where(geometry => !geometry.IsEmpty).ToArray();
            if (parts.Length == 0) return GeometryFactory.CreatePolygon();
            Geometry merged;
            try { merged = UnaryUnionOp.Union((IEnumerable<Geometry>)parts); }
            catch { merged = UnaryUnionOp.Union((IEnumerable<Geometry>)parts.Select(geometry => geometry.Buffer(0)).ToArray()); }
            return merged.IsValid ? merged : merged.Buffer(0);
        }

        Geometry CandidateDifference(Geometry left, Geometry right)
        {
            try
            {
                var result = left.Difference(right);
                return result.IsValid ? result : result.Buffer(0);
            }
            catch
            {
                var result = left.Buffer(0).Difference(right.Buffer(0));
                return result.IsValid ? result : result.Buffer(0);
            }
        }

        static IEnumerable<LineString> Lines(Geometry geometry)
        {
            if (geometry is LineString line)
            {
                yield return line;
                yield break;
            }
            if (geometry is not GeometryCollection collection) yield break;
            for (var i = 0; i < collection.NumGeometries; i++)
                foreach (var nested in Lines(collection.GetGeometryN(i)))
                    yield return nested;
        }

        static string CoordinateKey(Coordinate coordinate) =>
            BitConverter.DoubleToInt64Bits(coordinate.X).ToString("X16", CultureInfo.InvariantCulture) + "," +
            BitConverter.DoubleToInt64Bits(coordinate.Y).ToString("X16", CultureInfo.InvariantCulture);

        static (int Count, int Distinct, int DuplicateOccurrences, int DuplicateGroups) SegmentStats(Geometry geometry)
        {
            var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
            var count = 0;
            foreach (var line in Lines(geometry))
            {
                var coordinates = line.Coordinates;
                for (var i = 1; i < coordinates.Length; i++)
                {
                    var first = CoordinateKey(coordinates[i - 1]);
                    var second = CoordinateKey(coordinates[i]);
                    var key = string.CompareOrdinal(first, second) <= 0 ? first + "|" + second : second + "|" + first;
                    occurrences.TryGetValue(key, out var seen);
                    occurrences[key] = seen + 1;
                    count++;
                }
            }
            return (count, occurrences.Count,
                occurrences.Sum(item => Math.Max(0, item.Value - 1)),
                occurrences.Count(item => item.Value > 1));
        }

        static int PolygonParts(Geometry geometry)
        {
            if (geometry.IsEmpty) return 0;
            if (geometry is Polygon) return 1;
            if (geometry is not GeometryCollection collection) return 0;
            var count = 0;
            for (var i = 0; i < collection.NumGeometries; i++) count += PolygonParts(collection.GetGeometryN(i));
            return count;
        }

        static int InteriorRings(Geometry geometry)
        {
            if (geometry.IsEmpty) return 0;
            if (geometry is Polygon polygon) return polygon.NumInteriorRings;
            if (geometry is not GeometryCollection collection) return 0;
            var count = 0;
            for (var i = 0; i < collection.NumGeometries; i++) count += InteriorRings(collection.GetGeometryN(i));
            return count;
        }

        static double LengthKm(Geometry geometry)
        {
            const double radiusKm = 6371.0088;
            double Distance(Coordinate a, Coordinate b)
            {
                var lat1 = a.Y * Math.PI / 180.0;
                var lat2 = b.Y * Math.PI / 180.0;
                var dLat = lat2 - lat1;
                var dLon = (b.X - a.X) * Math.PI / 180.0;
                var h = Math.Pow(Math.Sin(dLat / 2), 2) +
                    Math.Cos(lat1) * Math.Cos(lat2) * Math.Pow(Math.Sin(dLon / 2), 2);
                return 2 * radiusKm * Math.Asin(Math.Min(1, Math.Sqrt(h)));
            }
            return Lines(geometry).Sum(line =>
            {
                var coordinates = line.Coordinates;
                var length = 0.0;
                for (var i = 1; i < coordinates.Length; i++) length += Distance(coordinates[i - 1], coordinates[i]);
                return length;
            });
        }

        var phase13SourceExactAdjacencyGeometries = new Dictionary<string, Phase13AdjacencyGeometry>(StringComparer.Ordinal);
        var phase13RebuiltExactAdjacencyGeometries = new Dictionary<string, Phase13AdjacencyGeometry>(StringComparer.Ordinal);
        var phase13SourceOverlapGeometries = new Dictionary<string, Geometry>(StringComparer.Ordinal);
        var phase13RebuiltOverlapGeometries = new Dictionary<string, Geometry>(StringComparer.Ordinal);

        List<object> ExactAdjacencies(
            IReadOnlyDictionary<string, Geometry> geometries,
            Dictionary<string, Phase13AdjacencyGeometry>? geometryCache = null)
        {
            var values = geometries.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
            var pairs = new List<object>();
            for (var i = 0; i < values.Length; i++)
            for (var j = i + 1; j < values.Length; j++)
            {
                if (!values[i].Value.EnvelopeInternal.Intersects(values[j].Value.EnvelopeInternal)) continue;
                try
                {
                    var shared = values[i].Value.Boundary.Intersection(values[j].Value.Boundary);
                    var lengthDegrees = Lines(shared).Sum(line => line.Length);
                    if (lengthDegrees > 1e-6)
                    {
                        pairs.Add(new { a = values[i].Key, b = values[j].Key });
                        if (geometryCache is not null)
                            geometryCache[values[i].Key + "-" + values[j].Key] = new(shared, lengthDegrees);
                    }
                }
                catch { }
            }
            return pairs;
        }

        List<string> ToleranceOnlyAdjacencyKeys(
            IReadOnlyDictionary<string, Geometry> geometries,
            IEnumerable<string> exactAdjacencies)
        {
            var exact = exactAdjacencies.ToHashSet(StringComparer.Ordinal);
            var values = geometries.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
            var pairs = new List<string>();
            for (var i = 0; i < values.Length; i++)
            for (var j = i + 1; j < values.Length; j++)
            {
                if (exact.Contains(values[i].Key + "-" + values[j].Key) ||
                    !values[i].Value.EnvelopeInternal.Intersects(values[j].Value.EnvelopeInternal))
                    continue;
                if (ShareBoundarySegment(values[i].Value, values[j].Value))
                    pairs.Add(values[i].Key + "-" + values[j].Key);
            }
            return pairs;
        }

        List<object> PositiveAreaOverlaps(
            IReadOnlyDictionary<string, Geometry> geometries,
            Dictionary<string, Geometry>? geometryCache = null)
        {
            var values = geometries.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
            var pairs = new List<object>();
            for (var i = 0; i < values.Length; i++)
            for (var j = i + 1; j < values.Length; j++)
            {
                if (!values[i].Value.EnvelopeInternal.Intersects(values[j].Value.EnvelopeInternal)) continue;
                try
                {
                    var overlap = values[i].Value.Intersection(values[j].Value);
                    if (overlap.IsEmpty || overlap.Area <= 0) continue;
                    var bounds = overlap.EnvelopeInternal;
                    var key = values[i].Key + "-" + values[j].Key;
                    pairs.Add(new
                    {
                        a = values[i].Key, b = values[j].Key,
                        areaKm2 = GeometryAreaKm2(overlap),
                        bounds = new { minX = bounds.MinX, minY = bounds.MinY, maxX = bounds.MaxX, maxY = bounds.MaxY }
                    });
                    if (geometryCache is not null) geometryCache[key] = overlap;
                }
                catch (Exception error)
                {
                    pairs.Add(new { a = values[i].Key, b = values[j].Key, areaKm2 = (double?)null, error = error.Message });
                }
            }
            return pairs;
        }

        try
        {
            if (masks.Count == 0 || masks.Any(item => item.Value.IsEmpty || !item.Value.IsValid))
                throw new InvalidOperationException("Candidate masks must contain nonempty, valid territories.");
            var owners = masks.Keys.ToDictionary(code => code,
                code => ownerCodesByTerritory.TryGetValue(code, out var value) ? value : new[] { code },
                StringComparer.Ordinal);
            var sourceUnion = CandidateUnion(masks.Values);
            var sourceTopology = Stopwatch.StartNew();
            Console.WriteLine($"Candidate B {auditLabel}: source adjacency and overlap audit started for {masks.Count} masks.");
            List<string> ExactAdjacencyKeys(
                IReadOnlyDictionary<string, Geometry> geometries,
                Dictionary<string, Phase13AdjacencyGeometry>? geometryCache = null) =>
                ExactAdjacencies(geometries, geometryCache).Select(item =>
                {
                    var type = item.GetType();
                    return (string)type.GetProperty("a")!.GetValue(item)! + "-" +
                        (string)type.GetProperty("b")!.GetValue(item)!;
                }).ToList();
            var candidateVariantType = candidateVariant?.GetType();
            var precomputedAdjacencies = candidateVariantType?.GetProperty("exactAdjacencies")?.GetValue(candidateVariant) as IEnumerable<string>;
            var sourceAdjacencies = (precomputedAdjacencies ?? ExactAdjacencyKeys(masks,
                phase13Context is null ? null : phase13SourceExactAdjacencyGeometries)).ToArray();
            var precomputedOverlaps = candidateVariantType?.GetProperty("overlaps")?.GetValue(candidateVariant) as IEnumerable<object>;
            var sourceOverlaps = (precomputedOverlaps ?? PositiveAreaOverlaps(masks,
                phase13Context is null ? null : phase13SourceOverlapGeometries)).ToArray();
            var precomputedToleranceAdjacencies = candidateVariantType?.GetProperty("toleranceOnlyAdjacencies")?.GetValue(candidateVariant) as IEnumerable<string>;
            var sourceToleranceOnlyAdjacencies = (precomputedToleranceAdjacencies ??
                ToleranceOnlyAdjacencyKeys(masks, sourceAdjacencies)).ToArray();
            var sourceOverlapCount = sourceOverlaps.Length;
            var sourceTopologyMilliseconds = sourceTopology.ElapsedMilliseconds;
            Console.WriteLine($"Candidate B {auditLabel}: source topology completed in " +
                $"{sourceTopologyMilliseconds / 1000.0:F1}s.");
            var uncoveredSeeds = new List<object>();
            foreach (var city in cities)
            {
                if (!territoryByCityId.TryGetValue(city.Id, out var code) || !masks.TryGetValue(code, out var mask))
                {
                    uncoveredSeeds.Add(new { id = city.Id, name = city.Name, territoryCode = (string?)null,
                        city.Lat, city.Lon, distanceDegrees = (double?)null });
                    continue;
                }
                var seed = GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat));
                if (!mask.Covers(seed))
                    uncoveredSeeds.Add(new { id = city.Id, name = city.Name, territoryCode = code,
                        city.Lat, city.Lon, distanceDegrees = (double?)mask.Distance(seed) });
            }
            var ownerConflicts = owners.Where(item => item.Value.Length != 1)
                .Select(item => new { territoryCode = item.Key, ownerCodes = item.Value }).ToArray();
            await SaveCheckpoint("candidate-masks-ready", new
            {
                territoryCount = masks.Count, sourceTopologyMilliseconds, sourceCellCount = cities.Count,
                uncoveredCitySeedCount = uncoveredSeeds.Count,
                uncoveredCitySeedsLargestDistance = uncoveredSeeds.OrderByDescending(item =>
                    (double?)item.GetType().GetProperty("distanceDegrees")!.GetValue(item) ?? double.PositiveInfinity)
                    .Take(25).ToArray(),
                sourceMaskComponentCount = masks.Values.Sum(PolygonParts),
                sourceMaskInteriorRingCount = masks.Values.Sum(InteriorRings),
                sourceMaskUnionAreaKm2 = GeometryAreaKm2(sourceUnion),
                sourceMaskUnionComponentCount = PolygonParts(sourceUnion),
                sourceMaskUnionInteriorRingCount = InteriorRings(sourceUnion),
                exactSourceAdjacencyCount = sourceAdjacencies.Count(),
                sourceToleranceOnlyAdjacencyCount = sourceToleranceOnlyAdjacencies.Count(),
                sourceOverlapPairCount = sourceOverlapCount,
                sourceOverlaps,
                territoriesWithMultipleOwnerCodes = ownerConflicts
            });

            stage = "complete-contour-extraction";
            var phase = Stopwatch.StartNew();
            Console.WriteLine($"Candidate B {auditLabel}: complete contour extraction started.");
            await SaveCheckpoint("complete-contour-extraction-started", new
            {
                territoryCount = masks.Count, sourceCellCount = cities.Count,
                sourceMaskComponentCount = masks.Values.Sum(PolygonParts)
            });
            var contours = GeometryFactory.CreateGeometryCollection(masks.OrderBy(item => item.Key, StringComparer.Ordinal)
                .SelectMany(item => Lines(item.Value.Boundary)).Cast<Geometry>().ToArray());
            var contourExtractionMilliseconds = phase.ElapsedMilliseconds;
            var inputSegmentStats = SegmentStats(contours);
            await SaveCheckpoint("complete-contours-extracted", new
            {
                contourComponentCount = contours.NumGeometries,
                contourVertexCount = contours.NumPoints,
                inputSegmentStats, contourExtractionMilliseconds
            });

            stage = "noding-and-deduplication";
            phase.Restart();
            Console.WriteLine($"Candidate B {auditLabel}: NTS noding and dissolution started; " +
                $"{inputSegmentStats.Count:N0} input segments.");
            await SaveCheckpoint("noding-and-deduplication-started", new
            {
                inputSegmentStats, contourExtractionMilliseconds,
                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
            });
            var noded = UnaryUnionOp.Union((Geometry)contours);
            var nodingAndDissolutionMilliseconds = phase.ElapsedMilliseconds;
            var nodedSegmentStats = SegmentStats(noded);
            var nodedGeometryValid = noded.IsValid;
            await SaveCheckpoint("noding-and-deduplication-complete", new
            {
                nodedGeometryValid, nodedComponentCount = noded.NumGeometries,
                nodedVertexCount = noded.NumPoints, inputSegmentStats, nodedSegmentStats,
                nodingAndDissolutionMilliseconds
            });

            stage = "polygonization";
            phase.Restart();
            Console.WriteLine($"Candidate B {auditLabel}: polygonization started.");
            await SaveCheckpoint("polygonization-started", new
            {
                nodedSegmentStats, nodedGeometryValid,
                nodingAndDissolutionMilliseconds
            });
            var polygonizer = new NetTopologySuite.Operation.Polygonize.Polygonizer();
            polygonizer.Add(noded);
            var dangles = polygonizer.GetDangles().Cast<Geometry>().ToArray();
            var cutEdges = polygonizer.GetCutEdges().Cast<Geometry>().ToArray();
            var invalidRings = polygonizer.GetInvalidRingLines().Cast<Geometry>().ToArray();
            var faces = polygonizer.GetPolygons().Cast<Geometry>()
                .Where(face => !face.IsEmpty && face.Area > 0).ToArray();
            var faceExtractionMilliseconds = phase.ElapsedMilliseconds;
            await SaveCheckpoint("polygonization-complete", new
            {
                faceCount = faces.Length, invalidFaceCount = faces.Count(face => !face.IsValid),
                dangleCount = dangles.Length, cutEdgeCount = cutEdges.Length,
                invalidRingCount = invalidRings.Length, faceExtractionMilliseconds
            });
            stage = "face-attribution";
            phase.Restart();
            Console.WriteLine($"Candidate B {auditLabel}: face attribution started for {faces.Length:N0} faces.");
            await SaveCheckpoint("face-attribution-started", new
            {
                faceCount = faces.Length, maskCount = masks.Count, faceExtractionMilliseconds
            });
            var prepared = masks.ToDictionary(item => item.Key,
                item => NetTopologySuite.Geometries.Prepared.PreparedGeometryFactory.Prepare(item.Value),
                StringComparer.Ordinal);
            var index = new NetTopologySuite.Index.Strtree.STRtree<string>();
            foreach (var item in masks) index.Insert(item.Value.EnvelopeInternal, item.Key);
            index.Build();
            var assigned = masks.Keys.ToDictionary(code => code, _ => new List<Geometry>(), StringComparer.Ordinal);
            var ambiguousFaces = new List<object>();
            var multiSourceFaceCount = 0;
            var multiSourceFaceAreaKm2 = 0.0;
            var partialCoverageFaceCount = 0;
            var unassignedFaceCount = 0;
            var excludedWaterFaceCount = 0;

            for (var faceIndex = 0; faceIndex < faces.Length; faceIndex++)
            {
                if (faceIndex > 0 && faceIndex % 250 == 0)
                    Console.WriteLine($"Candidate B: face attribution {faceIndex}/{faces.Length}; elapsed={phase.ElapsedMilliseconds}ms.");
                var face = faces[faceIndex];
                var candidates = index.Query(face.EnvelopeInternal).Distinct(StringComparer.Ordinal).ToArray();
                var positive = new List<string>();
                var fullArea = new List<string>();
                foreach (var code in candidates)
                {
                    var mask = masks[code];
                    try
                    {
                        if (prepared[code].Covers(face))
                        {
                            positive.Add(code);
                            fullArea.Add(code);
                            continue;
                        }
                        if (!prepared[code].Intersects(face)) continue;
                        var overlap = face.Intersection(mask);
                        if (overlap.IsEmpty || overlap.Area <= 0) continue;
                        positive.Add(code);
                    }
                    catch
                    {
                        // The face remains unassigned and is captured in the ownership diagnostic.
                    }
                }
                if (positive.Count > 1)
                {
                    multiSourceFaceCount++;
                    multiSourceFaceAreaKm2 += GeometryAreaKm2(face);
                }
                if (positive.Count > fullArea.Count) partialCoverageFaceCount++;
                if (positive.Count > 0 && positive.Count == fullArea.Count)
                {
                    foreach (var code in fullArea) assigned[code].Add(face);
                    if (positive.Count > 1 && ambiguousFaces.Count < 100)
                    {
                        var bounds = face.EnvelopeInternal;
                        ambiguousFaces.Add(new
                        {
                            faceIndex, areaKm2 = GeometryAreaKm2(face),
                            centroid = new[] { face.Centroid.X, face.Centroid.Y },
                            territories = positive.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
                            bounds = new[] { bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY }
                        });
                    }
                    continue;
                }
                if (positive.Count > 0)
                {
                    unassignedFaceCount++;
                    if (ambiguousFaces.Count < 100)
                    {
                        var bounds = face.EnvelopeInternal;
                        ambiguousFaces.Add(new
                        {
                            faceIndex, areaKm2 = GeometryAreaKm2(face),
                            centroid = new[] { face.Centroid.X, face.Centroid.Y },
                            territories = positive.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
                            bounds = new[] { bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY }
                        });
                    }
                }
                else excludedWaterFaceCount++;
            }
            var attributionMilliseconds = phase.ElapsedMilliseconds;
            await SaveCheckpoint("face-attribution-complete", new
            {
                unassignedFaceCount, excludedWaterFaceCount, multiSourceFaceCount,
                multiSourceFaceAreaKm2, partialCoverageFaceCount,
                attributionMilliseconds
            });

            stage = "territory-surface-reconstruction";
            phase.Restart();
            var rebuilt = new Dictionary<string, Geometry>(StringComparer.Ordinal);
            var perTerritory = new List<object>();
            var territoryDifferenceGeometries = new Dictionary<string, (Geometry Gained, Geometry Lost)>(StringComparer.Ordinal);
            var gainedAreaKm2Total = 0.0;
            var lostAreaKm2Total = 0.0;
            double territoryDifferenceMilliseconds = 0;
            var topologicallyEqualTerritoryCount = 0;
            var territoryIndex = 0;
            foreach (var code in masks.Keys.OrderBy(code => code, StringComparer.Ordinal))
            {
                if (territoryIndex > 0 && territoryIndex % 20 == 0)
                    Console.WriteLine($"Candidate B {auditLabel}: territory union {territoryIndex}/{masks.Count}; " +
                        $"{phase.Elapsed.TotalSeconds:F1}s.");
                territoryIndex++;
                Geometry result;
                try
                {
                    result = assigned[code].Count == 0
                        ? GeometryFactory.CreatePolygon()
                        : UnaryUnionOp.Union(assigned[code].ToArray());
                }
                catch
                {
                    result = GeometryFactory.CreatePolygon();
                }
                rebuilt[code] = result;
                var sourceMask = masks[code];
                var equal = result.EqualsTopologically(sourceMask);
                if (equal) topologicallyEqualTerritoryCount++;
                var differenceTimer = Stopwatch.StartNew();
                var gainedGeometry = equal ? GeometryFactory.CreatePolygon() : CandidateDifference(result, sourceMask);
                var lostGeometry = equal ? GeometryFactory.CreatePolygon() : CandidateDifference(sourceMask, result);
                var gained = GeometryAreaKm2(gainedGeometry);
                var lost = GeometryAreaKm2(lostGeometry);
                territoryDifferenceMilliseconds += differenceTimer.Elapsed.TotalMilliseconds;
                territoryDifferenceGeometries[code] = (gainedGeometry, lostGeometry);
                gainedAreaKm2Total += gained;
                lostAreaKm2Total += lost;
                var sourceAreaKm2 = GeometryAreaKm2(sourceMask);
                var rebuiltAreaKm2 = GeometryAreaKm2(result);
                perTerritory.Add(new
                {
                    territoryCode = code, ownerCodes = owners[code],
                    sourceAreaKm2, rebuiltAreaKm2,
                    gainedAreaKm2 = gained, lostAreaKm2 = lost,
                    netAreaDeltaKm2 = rebuiltAreaKm2 - sourceAreaKm2,
                    sourceComponents = PolygonParts(sourceMask), rebuiltComponents = PolygonParts(result),
                    sourceInteriorRings = InteriorRings(sourceMask), rebuiltInteriorRings = InteriorRings(result),
                    valid = !result.IsEmpty && result.IsValid, topologicallyEqual = equal
                });
            }

            var validationMilliseconds = phase.ElapsedMilliseconds;
            await SaveCheckpoint("territory-surface-reconstruction-complete", new
            {
                reconstructedTerritoryCount = rebuilt.Count,
                missingTerritories = rebuilt.Where(item => item.Value.IsEmpty).Select(item => item.Key).ToArray(),
                invalidTerritories = rebuilt.Where(item => !item.Value.IsEmpty && !item.Value.IsValid)
                    .Select(item => item.Key).ToArray(),
                topologicallyEqualTerritoryCount,
                differenceOverlayMilliseconds = territoryDifferenceMilliseconds,
                retainedDifferenceGeometryCount = territoryDifferenceGeometries.Values.Count(item =>
                    !item.Gained.IsEmpty || !item.Lost.IsEmpty),
                validationMilliseconds
            });
            stage = "world-coverage-and-adjacency-validation";
            phase.Restart();
            Console.WriteLine($"Candidate B {auditLabel}: world coverage, adjacency and coastline validation started.");
            await SaveCheckpoint("world-coverage-and-adjacency-validation-started", new
            {
                reconstructedTerritoryCount = rebuilt.Count,
                topologicallyEqualTerritoryCount,
                sourceOverlapPairCount = sourceOverlapCount,
                validationMilliseconds,
                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
            });
            var rebuiltUnionTimer = Stopwatch.StartNew();
            await SaveCheckpoint("rebuilt-world-union-started", new { territoryCount = rebuilt.Count });
            var rebuiltUnion = CandidateUnion(rebuilt.Values);
            var rebuiltUnionTopologicallyEqualToSource = rebuiltUnion.EqualsTopologically(sourceUnion);
            await SaveCheckpoint("rebuilt-world-union-complete", new
            {
                componentCount = PolygonParts(rebuiltUnion),
                sourceUnionComponentCount = PolygonParts(sourceUnion),
                areaKm2 = GeometryAreaKm2(rebuiltUnion),
                topologicallyEqualToSource = rebuiltUnionTopologicallyEqualToSource,
                elapsedMilliseconds = rebuiltUnionTimer.ElapsedMilliseconds
            });
            var allTerritoriesTopologicallyEqual = topologicallyEqualTerritoryCount == masks.Count;
            var canReuseSourceTopology = allTerritoriesTopologicallyEqual && rebuiltUnionTopologicallyEqualToSource;
            var coverageDifferenceTimer = Stopwatch.StartNew();
            await SaveCheckpoint("candidate-world-coverage-difference-started", new
            {
                sourceOverlapPairCount = sourceOverlapCount,
                allTerritoriesTopologicallyEqual,
                rebuiltUnionTopologicallyEqualToSource
            });
            Geometry gainedWorldCoverage;
            Geometry lostWorldCoverage;
            string worldCoverageDifferenceMethod;
            if (canReuseSourceTopology)
            {
                gainedWorldCoverage = GeometryFactory.CreatePolygon();
                lostWorldCoverage = GeometryFactory.CreatePolygon();
                worldCoverageDifferenceMethod = "all-territories-topologically-equal-to-source";
            }
            else if (sourceOverlapCount == 0)
            {
                var territorialGainGeometries = territoryDifferenceGeometries.Values
                    .Select(item => item.Gained).Where(geometry => !geometry.IsEmpty).ToArray();
                var territorialLossGeometries = territoryDifferenceGeometries.Values
                    .Select(item => item.Lost).Where(geometry => !geometry.IsEmpty).ToArray();
                await SaveCheckpoint("candidate-world-coverage-gain-union-started", new
                {
                    inputGeometryCount = territorialGainGeometries.Length
                });
                var territorialGainUnion = CandidateUnion(territorialGainGeometries);
                await SaveCheckpoint("candidate-world-coverage-gain-union-complete", new
                {
                    componentCount = PolygonParts(territorialGainUnion),
                    areaKm2 = GeometryAreaKm2(territorialGainUnion)
                });
                await SaveCheckpoint("candidate-world-coverage-loss-union-started", new
                {
                    inputGeometryCount = territorialLossGeometries.Length
                });
                var territorialLossUnion = CandidateUnion(territorialLossGeometries);
                await SaveCheckpoint("candidate-world-coverage-loss-union-complete", new
                {
                    componentCount = PolygonParts(territorialLossUnion),
                    areaKm2 = GeometryAreaKm2(territorialLossUnion)
                });
                gainedWorldCoverage = territorialGainUnion.IsEmpty
                    ? GeometryFactory.CreatePolygon()
                    : CandidateDifference(territorialGainUnion, sourceUnion);
                lostWorldCoverage = territorialLossUnion.IsEmpty || territorialGainUnion.IsEmpty
                    ? territorialLossUnion
                    : CandidateDifference(territorialLossUnion, territorialGainUnion);
                worldCoverageDifferenceMethod = "territory-differences-with-disjoint-source-mask-partition";
            }
            else
            {
                gainedWorldCoverage = CandidateDifference(rebuiltUnion, sourceUnion);
                lostWorldCoverage = CandidateDifference(sourceUnion, rebuiltUnion);
                worldCoverageDifferenceMethod = "independent-world-union-difference-fallback-overlapping-source-masks";
            }
            var gainedWorldCoverageKm2 = GeometryAreaKm2(gainedWorldCoverage);
            var lostWorldCoverageKm2 = GeometryAreaKm2(lostWorldCoverage);
            var worldAreaDifferenceKm2 = GeometryAreaKm2(sourceUnion) - GeometryAreaKm2(rebuiltUnion);
            var worldAreaIdentityResidualKm2 = Math.Abs(worldAreaDifferenceKm2 -
                (lostWorldCoverageKm2 - gainedWorldCoverageKm2));
            if (worldCoverageDifferenceMethod == "territory-differences-with-disjoint-source-mask-partition" &&
                worldAreaIdentityResidualKm2 > 0.001)
                throw new InvalidOperationException($"Territory-partitioned Method B coverage differs from the independent world-union area check by {worldAreaIdentityResidualKm2:R} km².");
            await SaveCheckpoint("candidate-world-coverage-difference-complete", new
            {
                method = worldCoverageDifferenceMethod,
                gainedCoverageKm2 = gainedWorldCoverageKm2,
                lostCoverageKm2 = lostWorldCoverageKm2,
                areaIdentityResidualKm2 = worldAreaIdentityResidualKm2,
                elapsedMilliseconds = coverageDifferenceTimer.ElapsedMilliseconds
            });

            var rebuiltAdjacencyTimer = Stopwatch.StartNew();
            await SaveCheckpoint("rebuilt-territory-adjacencies-started", new
            {
                reuseSourceResults = canReuseSourceTopology,
                territoryCount = rebuilt.Count
            });
            string[] rebuiltAdjacencies = canReuseSourceTopology
                ? sourceAdjacencies
                : ExactAdjacencyKeys(rebuilt,
                    phase13Context is null ? null : phase13RebuiltExactAdjacencyGeometries).ToArray();
            if (canReuseSourceTopology && phase13Context is not null)
            {
                foreach (var item in phase13SourceExactAdjacencyGeometries)
                    phase13RebuiltExactAdjacencyGeometries[item.Key] = item.Value;
            }
            await SaveCheckpoint("rebuilt-territory-adjacencies-complete", new
            {
                exactAdjacencyCount = rebuiltAdjacencies.Length,
                reusedSourceResults = canReuseSourceTopology,
                elapsedMilliseconds = rebuiltAdjacencyTimer.ElapsedMilliseconds
            });
            var sourceAdjacencySet = sourceAdjacencies.ToHashSet(StringComparer.Ordinal);
            var rebuiltAdjacencySet = rebuiltAdjacencies.ToHashSet(StringComparer.Ordinal);
            string[] rebuiltToleranceOnlyAdjacencies = canReuseSourceTopology
                ? sourceToleranceOnlyAdjacencies
                : ToleranceOnlyAdjacencyKeys(rebuilt, rebuiltAdjacencies).ToArray();
            var sourceToleranceSet = sourceToleranceOnlyAdjacencies.ToHashSet(StringComparer.Ordinal);
            var rebuiltToleranceSet = rebuiltToleranceOnlyAdjacencies.ToHashSet(StringComparer.Ordinal);
            var coastlineDifferenceKm = 0.0;
            var coastlineTimer = Stopwatch.StartNew();
            await SaveCheckpoint("rebuilt-coastline-validation-started", new
            {
                reuseSourceResults = canReuseSourceTopology,
                sourceUnionTopologicallyEqual = rebuiltUnionTopologicallyEqualToSource
            });
            if (!canReuseSourceTopology)
            {
                coastlineDifferenceKm = double.PositiveInfinity;
                try { coastlineDifferenceKm = LengthKm(sourceUnion.Boundary.SymmetricDifference(rebuiltUnion.Boundary)); }
                catch { }
            }
            await SaveCheckpoint("rebuilt-coastline-validation-complete", new
            {
                coastlineDifferenceKm,
                reusedSourceResults = canReuseSourceTopology,
                elapsedMilliseconds = coastlineTimer.ElapsedMilliseconds
            });

            var overlapAuditTimer = Stopwatch.StartNew();
            await SaveCheckpoint("rebuilt-territory-overlap-audit-started", new
            {
                reuseSourceResults = canReuseSourceTopology,
                territoryCount = rebuilt.Count
            });
            object[] outputOverlaps = canReuseSourceTopology
                ? sourceOverlaps
                : PositiveAreaOverlaps(rebuilt,
                    phase13Context is null ? null : phase13RebuiltOverlapGeometries).ToArray();
            if (canReuseSourceTopology && phase13Context is not null)
            {
                foreach (var item in phase13SourceOverlapGeometries)
                    phase13RebuiltOverlapGeometries[item.Key] = item.Value;
            }
            await SaveCheckpoint("rebuilt-territory-overlap-audit-complete", new
            {
                overlapPairCount = outputOverlaps.Length,
                reusedSourceResults = canReuseSourceTopology,
                elapsedMilliseconds = overlapAuditTimer.ElapsedMilliseconds
            });
            var candidateOutputValidationMilliseconds = phase.ElapsedMilliseconds;
            object? phase13InspectionArtifacts = null;
            if (phase13Context is not null)
            {
                stage = "phase13-cell-regeneration-and-viewer-export";
                phase13ExportTimer = Stopwatch.StartNew();
                await SaveCheckpoint("phase13-cell-regeneration-and-viewer-export-started", new
                {
                    sourceCellCount = cities.Count,
                    rebuiltTerritoryCount = rebuilt.Count,
                    sourceHashes = phase13Context.SourceHashes,
                    processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
                });
                phase13InspectionArtifacts = await WritePhase13InspectionArtifactsAsync(
                    outDir, masks, rebuilt, phase13Context.BaselineMasks, cities,
                    territoryByCityId, phase13OwnerCodeByCityId ?? territoryByCityId,
                    phase13Context.SourceEdges, phase13Context.PublishedTerritoryAdjacencies,
                    phase13Context.Variant, phase13Context.SourceHashes,
                    phase13Context.RegionalNaturalEarthFeatures,
                    phase13Context.ExclusiveTerritoryCorrections,
                    phase13Context.AbuMusaCorrection,
                    new Phase13TopologyContext(
                        sourceUnion,
                        rebuiltUnion,
                        sourceAdjacencies.ToArray(),
                        sourceToleranceOnlyAdjacencies.ToArray(),
                        rebuiltAdjacencies,
                        rebuiltToleranceOnlyAdjacencies.ToArray(),
                        sourceOverlaps.ToArray(),
                        outputOverlaps.ToArray(),
                        phase13SourceExactAdjacencyGeometries,
                        phase13RebuiltExactAdjacencyGeometries,
                        phase13SourceOverlapGeometries,
                        phase13RebuiltOverlapGeometries,
                        perTerritory.ToArray(),
                        territoryDifferenceGeometries,
                        coastlineDifferenceKm,
                        candidateOutputValidationMilliseconds),
                    phase13ExportTimer);
            }
            var resultSummary = new
            {
                schemaVersion = 1, status = "completed",
                variant = candidateVariantName,
                auditLabel,
                experimentalOnly = true, publishedGraphModified = false,
                reconstructionMethod = "All source contours -> NTS UnaryUnion noding and dissolution -> Polygonizer -> whole-face mask coverage attribution; no area tolerance is used to assign a partially covered face.",
                sourceCellCount = cities.Count,
                sourceMaskTerritoryCount = masks.Count,
                sourceMaskUncoveredCitySeedCount = uncoveredSeeds.Count,
                sourceMaskUncoveredCitySeedSamples = uncoveredSeeds.Take(25).ToArray(),
                sourceMaskComponentCount = masks.Values.Sum(PolygonParts),
                sourceMaskInteriorRingCount = masks.Values.Sum(InteriorRings),
                sourceMaskUnionAreaKm2 = GeometryAreaKm2(sourceUnion),
                sourceMaskUnionComponentCount = PolygonParts(sourceUnion),
                sourceMaskUnionInteriorRingCount = InteriorRings(sourceUnion),
                sourceExactAdjacencyCount = sourceAdjacencySet.Count,
                sourceToleranceOnlyAdjacencyCount = sourceToleranceOnlyAdjacencies.Count(),
                sourceOverlapPairCount = sourceOverlapCount,
                sourceOverlaps,
                contourComponentCount = contours.NumGeometries,
                contourVertexCount = contours.NumPoints,
                inputSegmentStats, nodedSegmentStats, nodedGeometryValid,
                nodedComponentCount = noded.NumGeometries, nodedVertexCount = noded.NumPoints,
                faceCount = faces.Length,
                invalidFaceCount = faces.Count(face => !face.IsValid),
                dangleCount = dangles.Length, dangleLengthDegrees = dangles.Sum(item => item.Length),
                cutEdgeCount = cutEdges.Length, cutEdgeLengthDegrees = cutEdges.Sum(item => item.Length),
                invalidRingCount = invalidRings.Length, invalidRingLengthDegrees = invalidRings.Sum(item => item.Length),
                reconstructedTerritoryCount = rebuilt.Count,
                missingTerritories = rebuilt.Where(item => item.Value.IsEmpty).Select(item => item.Key).ToArray(),
                invalidTerritories = rebuilt.Where(item => !item.Value.IsEmpty && !item.Value.IsValid).Select(item => item.Key).ToArray(),
                topologicallyEqualTerritoryCount,
                allTerritoriesTopologicallyEqual,
                reusedSourceTopologyResults = canReuseSourceTopology,
                unassignedFaceCount, excludedWaterFaceCount, multiSourceFaceCount, multiSourceFaceAreaKm2,
                partialCoverageFaceCount,
                ambiguousFaceSamples = ambiguousFaces,
                reconstructedAdjacencyCount = rebuiltAdjacencies.Length,
                reconstructedToleranceOnlyAdjacencyCount = rebuiltToleranceOnlyAdjacencies.Length,
                lostAdjacencies = sourceAdjacencies.Except(rebuiltAdjacencySet, StringComparer.Ordinal).ToArray(),
                addedAdjacencies = rebuiltAdjacencies.Except(sourceAdjacencySet, StringComparer.Ordinal).ToArray(),
                sourceToleranceOnlyAdjacencies,
                reconstructedToleranceOnlyAdjacencies = rebuiltToleranceOnlyAdjacencies,
                lostToleranceOnlyAdjacencies = sourceToleranceOnlyAdjacencies.Except(rebuiltToleranceSet, StringComparer.Ordinal).ToArray(),
                addedToleranceOnlyAdjacencies = rebuiltToleranceOnlyAdjacencies.Except(sourceToleranceSet, StringComparer.Ordinal).ToArray(),
                reconstructedOverlapPairCount = outputOverlaps.Length,
                reconstructedOverlaps = outputOverlaps,
                sourceUnionAreaKm2 = GeometryAreaKm2(sourceUnion),
                reconstructedUnionAreaKm2 = GeometryAreaKm2(rebuiltUnion),
                gainedWorldCoverageKm2, lostWorldCoverageKm2,
                worldCoverageDifferenceMethod,
                worldAreaIdentityResidualKm2,
                sourceUnionComponentCount = PolygonParts(sourceUnion),
                reconstructedUnionComponentCount = PolygonParts(rebuiltUnion),
                sourceUnionInteriorRingCount = InteriorRings(sourceUnion),
                reconstructedUnionInteriorRingCount = InteriorRings(rebuiltUnion),
                coastlineSymmetricDifferenceKm = coastlineDifferenceKm,
                totalTerritoryGainedAreaKm2 = gainedAreaKm2Total,
                totalTerritoryLostAreaKm2 = lostAreaKm2Total,
                territories = perTerritory,
                phase13InspectionArtifacts,
                phaseDurationsMilliseconds = new
                {
                    sourceTopologyMilliseconds, contourExtractionMilliseconds, nodingAndDissolutionMilliseconds,
                    faceExtractionMilliseconds, attributionMilliseconds,
                    outputTerritorySurfaceComparisonMilliseconds = validationMilliseconds,
                    rebuiltWorldUnionMilliseconds = rebuiltUnionTimer.ElapsedMilliseconds,
                    worldCoverageDifferenceMilliseconds = coverageDifferenceTimer.ElapsedMilliseconds,
                    rebuiltAdjacencyAuditMilliseconds = rebuiltAdjacencyTimer.ElapsedMilliseconds,
                    coastlineValidationMilliseconds = coastlineTimer.ElapsedMilliseconds,
                    overlapAuditMilliseconds = overlapAuditTimer.ElapsedMilliseconds,
                    worldCoverageAdjacencyAndCoastlineValidationMilliseconds = candidateOutputValidationMilliseconds
                },
                elapsedMilliseconds = total.ElapsedMilliseconds,
                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
            };
            await SaveCheckpoint("completed", resultSummary);
            return resultSummary;
        }
        catch (Exception error)
        {
            var failure = new
            {
                schemaVersion = 1, status = "failed",
                variant = candidateVariantName,
                auditLabel,
                experimentalOnly = true, publishedGraphModified = false, stage,
                errorType = error.GetType().FullName, error = error.Message,
                elapsedMilliseconds = total.ElapsedMilliseconds,
                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
            };
            try { await SaveCheckpoint("failed", failure); } catch { }
            Console.WriteLine($"Candidate B failed at {stage}: {error.GetType().Name}: {error.Message}");
            return failure;
        }
    }

    static Dictionary<string, Dictionary<string, List<Geometry>>> CreateLayerMap(
        IEnumerable<string> territoryCodes,
        IEnumerable<string> sources) =>
        territoryCodes.ToDictionary(
            code => code,
            _ => sources.ToDictionary(source => source, _ => new List<Geometry>(), StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase);

    static int CountPolygonParts(Geometry geometry)
    {
        var polygons = new List<Polygon>();
        CollectPolygonParts(geometry, polygons);
        return polygons.Count;
    }

    static double GeometryAreaKm2(Geometry geometry)
    {
        var polygons = new List<Polygon>();
        CollectPolygonParts(geometry, polygons);
        return polygons.Sum(polygon =>
        {
            var area = RingAreaKm2((LinearRing)polygon.ExteriorRing);
            for (var i = 0; i < polygon.NumInteriorRings; i++)
                area -= RingAreaKm2((LinearRing)polygon.GetInteriorRingN(i));
            return Math.Max(0, area);
        });
    }

    static double RingAreaKm2(LinearRing ring)
    {
        const double earthRadiusKm = 6371.0088;
        var coordinates = ring.Coordinates;
        if (coordinates.Length < 4) return 0;
        var longitudes = new double[coordinates.Length];
        longitudes[0] = coordinates[0].X;
        for (var i = 1; i < coordinates.Length; i++)
        {
            var longitude = coordinates[i].X;
            while (longitude - longitudes[i - 1] > 180) longitude -= 360;
            while (longitude - longitudes[i - 1] < -180) longitude += 360;
            longitudes[i] = longitude;
        }

        var twiceArea = 0.0;
        for (var i = 0; i < coordinates.Length - 1; i++)
        {
            var x1 = earthRadiusKm * longitudes[i] * Math.PI / 180.0;
            var x2 = earthRadiusKm * longitudes[i + 1] * Math.PI / 180.0;
            var y1 = earthRadiusKm * Math.Sin(coordinates[i].Y * Math.PI / 180.0);
            var y2 = earthRadiusKm * Math.Sin(coordinates[i + 1].Y * Math.PI / 180.0);
            twiceArea += x1 * y2 - x2 * y1;
        }
        return Math.Abs(twiceArea) / 2.0;
    }

    static IEnumerable<string> ReadTerritoryCodes(
        JsonElement properties,
        IReadOnlySet<string> wanted,
        bool allowPostalFallback = false)
    {
        var direct = ReadIso2(properties, allowPostalFallback);
        if (direct is not null && wanted.Contains(direct))
            yield return direct;

        string? ReadName(string key)
        {
            if (!properties.TryGetProperty(key, out var value)) return null;
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        var names = new[]
        {
            ReadName("NAME"), ReadName("NAME_LONG"), ReadName("ADMIN"),
            ReadName("GEOUNIT"), ReadName("SUBUNIT"), ReadName("BRK_NAME"),
            ReadName("FORMAL_EN")
        }.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();

        foreach (var (code, aliases) in TerritoryNameAliases)
        {
            if (!wanted.Contains(code)) continue;
            if (names.Any(name => aliases.Any(alias =>
                    string.Equals(name, alias, StringComparison.OrdinalIgnoreCase))))
                yield return code;
        }

        // Natural Earth often encodes Taiwan/Kosovo with non-ISO admin-0 codes.
        if (properties.TryGetProperty("ADM0_A3", out var a3) && a3.ValueKind == JsonValueKind.String)
        {
            var code = a3.GetString() switch
            {
                "TWN" => "TW",
                "KOS" => "XK",
                _ => null
            };
            if (code is not null && wanted.Contains(code))
                yield return code;
        }
    }

    static string? ReadIso2(JsonElement properties, bool allowPostalFallback = false)
    {
        var keys = allowPostalFallback
            ? new[] { "ISO_A2", "ISO_A2_EH", "WB_A2", "POSTAL" }
            : new[] { "ISO_A2", "ISO_A2_EH", "WB_A2" };
        foreach (var key in keys)
        {
            if (!properties.TryGetProperty(key, out var value)) continue;
            var code = value.GetString();
            if (!string.IsNullOrWhiteSpace(code) && code != "-99")
                return code;
        }

        return null;
    }

    static Geometry? ParseGeoJsonGeometry(JsonElement geometry)
    {
        if (!geometry.TryGetProperty("type", out var typeElement)) return null;
        if (!geometry.TryGetProperty("coordinates", out var coordinates)) return null;

        return typeElement.GetString() switch
        {
            "Polygon" => ParsePolygon(coordinates),
            "MultiPolygon" => GeometryFactory.CreateMultiPolygon(
                coordinates.EnumerateArray().Select(ParsePolygon).ToArray()),
            _ => null
        };
    }

    static Polygon ParsePolygon(JsonElement polygonCoordinates)
    {
        var rings = polygonCoordinates.EnumerateArray()
            .Select(ParseRing)
            .ToArray();

        if (rings.Length == 0)
            return GeometryFactory.CreatePolygon();

        return GeometryFactory.CreatePolygon(
            rings[0],
            rings.Skip(1).ToArray());
    }

    static LinearRing ParseRing(JsonElement ringCoordinates)
    {
        var coords = ringCoordinates.EnumerateArray()
            .Select(point =>
            {
                var values = point.EnumerateArray().ToArray();
                return new Coordinate(values[0].GetDouble(), values[1].GetDouble());
            })
            .ToList();

        if (coords.Count > 0 && !coords[0].Equals2D(coords[^1]))
            coords.Add(new Coordinate(coords[0]));

        return GeometryFactory.CreateLinearRing(coords.ToArray());
    }

    static bool SharesVoronoiEdge(List<Pt> poly, Pt site, Pt other)
    {
        if (poly.Count < 2) return false;

        var a = other.X - site.X;
        var b = other.Y - site.Y;
        var c = (other.X * other.X + other.Y * other.Y
               - site.X * site.X - site.Y * site.Y) / 2.0;
        var scale = Math.Max(1.0, Math.Sqrt(a * a + b * b));
        var tolerance = 1e-7 * scale;

        for (var i = 0; i < poly.Count; i++)
        {
            var p = poly[i];
            var q = poly[(i + 1) % poly.Count];

            var dp = Math.Abs(a * p.X + b * p.Y - c);
            var dq = Math.Abs(a * q.X + b * q.Y - c);
            if (dp > tolerance || dq > tolerance) continue;

            var len = Math.Sqrt(
                (p.X - q.X) * (p.X - q.X) +
                (p.Y - q.Y) * (p.Y - q.Y));

            if (len > 1e-6) return true;
        }

        return false;
    }

    static bool ShareBoundarySegment(Geometry a, Geometry b)
    {
        if (a.IsEmpty || b.IsEmpty) return false;

        const double tolerance = 1e-5; // about one metre in latitude

        var envA = new Envelope(a.EnvelopeInternal);
        envA.ExpandBy(tolerance);
        if (!envA.Intersects(b.EnvelopeInternal)) return false;

        try
        {
            var shared = a.Boundary.Intersection(b.Boundary);
            if (!shared.IsEmpty && shared.Length > 1e-6) return true;
        }
        catch
        {
            // Fall through to the tolerance-based test below.
        }

        // Natural Earth borders and independently clipped cells can differ by tiny
        // floating-point amounts. A buffered boundary overlap recovers real shared
        // segments while rejecting ordinary point-only corner contacts.
        try
        {
            var overlap = a.Boundary.Buffer(tolerance).Intersection(b.Boundary.Buffer(tolerance));
            return !overlap.IsEmpty && overlap.Area > 5e-10;
        }
        catch
        {
            return false;
        }
    }

    static List<Pt> ClipCloserTo(List<Pt> poly, Pt site, Pt other)
    {
        if (poly.Count == 0) return poly;

        var a = other.X - site.X;
        var b = other.Y - site.Y;
        var c = (other.X * other.X + other.Y * other.Y - site.X * site.X - site.Y * site.Y) / 2.0;

        static double Eval(Pt p, double a, double b, double c) => a * p.X + b * p.Y - c;
        const double eps = 1e-10;

        var result = new List<Pt>();
        var prev = poly[^1];
        var prevValue = Eval(prev, a, b, c);
        var prevInside = prevValue <= eps;

        foreach (var curr in poly)
        {
            var currValue = Eval(curr, a, b, c);
            var currInside = currValue <= eps;

            if (currInside != prevInside)
            {
                var denom = prevValue - currValue;
                if (Math.Abs(denom) > 1e-15)
                {
                    var t = prevValue / denom;
                    result.Add(new Pt(
                        prev.X + (curr.X - prev.X) * t,
                        prev.Y + (curr.Y - prev.Y) * t));
                }
            }

            if (currInside) result.Add(curr);
            prev = curr;
            prevValue = currValue;
            prevInside = currInside;
        }

        return result;
    }

    static async Task<List<City>> LoadAsync(HttpClient http, string code, long minPopulation)
    {
        var cacheDir = Path.Combine("data", "raw", "geonames");
        Directory.CreateDirectory(cacheDir);
        var zipPath = Path.Combine(cacheDir, code + ".zip");

        if (!File.Exists(zipPath))
        {
            var url = $"https://download.geonames.org/export/dump/{code}.zip";
            await using var input = await http.GetStreamAsync(url);
            await using var output = File.Create(zipPath);
            await input.CopyToAsync(output);
        }

        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry(code + ".txt") ?? throw new InvalidOperationException($"Missing {code}.txt");
        using var reader = new StreamReader(entry.Open());
        var cities = new List<City>();

        while (await reader.ReadLineAsync() is { } line)
        {
            var f = line.Split('\t');
            if (f.Length < 15 || f[6] != "P") continue;
            if (!long.TryParse(f[14], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pop) || pop < minPopulation) continue;
            if (!long.TryParse(f[0], out var id)) continue;
            if (!double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)) continue;
            if (!double.TryParse(f[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) continue;
            cities.Add(new City(id, f[1], code, lat, lon, pop));
        }

        return cities;
    }
}

