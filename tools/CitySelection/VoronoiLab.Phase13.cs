using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Distance;
using NetTopologySuite.Operation.Union;

static partial class VoronoiLab
{
    private sealed record Phase13InspectionContext(
        IReadOnlyDictionary<string, Geometry> BaselineMasks,
        object SourceHashes,
        object RegionalNaturalEarthFeatures,
        IReadOnlyCollection<(long A, long B)> SourceEdges,
        string[] PublishedTerritoryAdjacencies,
        string Variant,
        object ExclusiveTerritoryCorrections,
        object AbuMusaCorrection);

    private sealed record Phase13CellGeometry(City City, string TerritoryCode, string OwnerCode, Geometry Geometry);

    private static async Task<object> WritePhase13InspectionArtifactsAsync(
        string outDir,
        IReadOnlyDictionary<string, Geometry> masks,
        IReadOnlyDictionary<string, Geometry> rebuiltTerritories,
        IReadOnlyDictionary<string, Geometry> baselineMasks,
        IReadOnlyList<City> cities,
        IReadOnlyDictionary<long, string> territoryByCityId,
        IReadOnlyDictionary<long, string> ownerCodeByCityId,
        IReadOnlyCollection<(long A, long B)> sourceEdges,
        string[] publishedTerritoryAdjacencies,
        string variant,
        object sourceHashes,
        object regionalNaturalEarthFeatures,
        object exclusiveTerritoryCorrections,
        object abuMusaCorrection,
        Stopwatch? phase13TotalTimer)
    {
        var total = Stopwatch.StartNew();
        var sourceGraphTimer = Stopwatch.StartNew();
        var stageTimer = Stopwatch.StartNew();
        var checkpointPath = Path.Combine(outDir, "global-frontier-phase13-checkpoint.json");
        async Task SaveCheckpoint(string stage, object? details = null)
        {
            var checkpoint = new
            {
                schema = "world-conquest.phase13-checkpoint.v1",
                status = "running",
                stage,
                variant,
                generatedAtUtc = DateTime.UtcNow,
                elapsedMilliseconds = total.ElapsedMilliseconds,
                stageElapsedMilliseconds = stageTimer.ElapsedMilliseconds,
                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64,
                details
            };
            await File.WriteAllTextAsync(checkpointPath,
                JsonSerializer.Serialize(checkpoint, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Phase 1.3: {stage}; total={total.Elapsed.TotalSeconds:F1}s, phase={stageTimer.Elapsed.TotalSeconds:F1}s, working-set={Process.GetCurrentProcess().WorkingSet64:N0} bytes.");
            stageTimer.Restart();
            if ((phase13TotalTimer ?? total).Elapsed > TimeSpan.FromMinutes(19))
                throw new TimeoutException($"Phase 1.3 diagnostic budget reached before {stage}; checkpoint saved at {checkpointPath}.");
        }

        await SaveCheckpoint("started");
        var graphPath = Path.Combine("docs", "voronoi-graph.json");
        var graphBytes = await File.ReadAllBytesAsync(graphPath);
        var graphSha256 = Convert.ToHexString(SHA256.HashData(graphBytes)).ToLowerInvariant();
        using var graph = JsonDocument.Parse(graphBytes);
        var graphCells = graph.RootElement.GetProperty("cells").EnumerateArray().ToArray();
        if (graphCells.Length != 9895 || masks.Count != 243 || rebuiltTerritories.Count != 243)
            throw new InvalidOperationException("Phase 1.3 expects 9,895 graph cells and 243 source/reconstructed territories.");

        var sourceGeometryById = graphCells.ToDictionary(
            item => item.GetProperty("id").GetInt64(),
            item => ParseGeoJsonGeometry(item.GetProperty("geometry")) ??
                throw new InvalidOperationException($"Published graph cell {item.GetProperty("id").GetInt64()} has an unreadable geometry."));
        var originalInvalidCells = graphCells
            .Where(item => sourceGeometryById[item.GetProperty("id").GetInt64()] is { IsValid: false })
            .Select(item => item.GetProperty("id").GetInt64())
            .ToArray();

        var publishedTerritories = new Dictionary<string, Geometry>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in graphCells.GroupBy(item => item.GetProperty("territoryCode").GetString() ?? "",
                     StringComparer.OrdinalIgnoreCase))
        {
            var parts = group.Select(item => sourceGeometryById[item.GetProperty("id").GetInt64()])
                .Where(geometry => !geometry.IsEmpty)
                .Select(geometry => geometry.IsValid ? geometry : geometry.Buffer(0))
                .ToArray();
            if (parts.Length == 0) continue;
            Geometry union;
            try { union = UnaryUnionOp.Union(parts); }
            catch { union = UnaryUnionOp.Union(parts.Select(geometry => geometry.Buffer(0)).ToArray()); }
            publishedTerritories[group.Key] = union.IsValid ? union : union.Buffer(0);
        }
        await SaveCheckpoint("published-graph-loaded", new
        {
            graphSha256,
            cellCount = graphCells.Length,
            territoryCount = publishedTerritories.Count,
            invalidCellIds = originalInvalidCells,
            elapsedMilliseconds = sourceGraphTimer.ElapsedMilliseconds
        });
        var sourceGraphMilliseconds = sourceGraphTimer.ElapsedMilliseconds;

        (List<object> Rows, long ElapsedMilliseconds, Dictionary<string, int> BucketCounts) BuildCityInventory(
            IReadOnlyDictionary<string, Geometry> inventoryMasks,
            IReadOnlyDictionary<long, string> inventoryTerritoryByCityId,
            IReadOnlyDictionary<long, string> inventoryOwnerByCityId,
            string label)
        {
            var timer = Stopwatch.StartNew();
            var prepared = inventoryMasks.ToDictionary(item => item.Key,
                item => NetTopologySuite.Geometries.Prepared.PreparedGeometryFactory.Prepare(item.Value),
                StringComparer.OrdinalIgnoreCase);
            var index = new STRtree<string>();
            foreach (var item in inventoryMasks) index.Insert(item.Value.EnvelopeInternal, item.Key);
            index.Build();
            var rows = new List<object>();
            var scanned = 0;
            foreach (var city in cities.OrderBy(city => city.Id))
            {
                scanned++;
                var code = inventoryTerritoryByCityId[city.Id];
                if (!inventoryMasks.TryGetValue(code, out var mask))
                    throw new InvalidOperationException($"{label}: no expected territory mask for city {city.Id} ({code}).");
                var coordinate = new Coordinate(city.Lon, city.Lat);
                var point = GeometryFactory.CreatePoint(coordinate);
                if (prepared[code].Covers(point)) continue;

                var nearestPair = DistanceOp.NearestPoints(point, mask);
                var nearest = nearestPair.Length > 1 ? nearestPair[1] : coordinate;
                var distanceMeters = HaversineMeters(coordinate, nearest);
                var distanceDegrees = mask.Distance(point);
                var coveringOtherMasks = index.Query(point.EnvelopeInternal)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(other => !string.Equals(other, code, StringComparison.OrdinalIgnoreCase) && prepared[other].Covers(point))
                    .OrderBy(other => other, StringComparer.Ordinal).ToArray();

                string? nearestAlternativeCode = null;
                var nearestAlternativeMeters = double.PositiveInfinity;
                foreach (var other in inventoryMasks)
                {
                    if (string.Equals(other.Key, code, StringComparison.OrdinalIgnoreCase)) continue;
                    var lowerBoundMeters = EnvelopeDistanceMeters(coordinate, other.Value.EnvelopeInternal);
                    if (lowerBoundMeters > nearestAlternativeMeters) continue;
                    var alternativePoints = DistanceOp.NearestPoints(point, other.Value);
                    if (alternativePoints.Length < 2) continue;
                    var candidateMeters = HaversineMeters(coordinate, alternativePoints[1]);
                    if (candidateMeters < nearestAlternativeMeters)
                    {
                        nearestAlternativeMeters = candidateMeters;
                        nearestAlternativeCode = other.Key;
                    }
                }

                var distanceTier = distanceMeters <= 10 ? "0-10m"
                    : distanceMeters <= 100 ? "10-100m"
                    : distanceMeters <= 1000 ? "100m-1km"
                    : distanceMeters <= 10000 ? "1-10km"
                    : ">10km";
                var frontierCandidate = coveringOtherMasks.Length > 0 ||
                    nearestAlternativeMeters <= Math.Max(100, distanceMeters * 1.5);
                var contextCandidate = coveringOtherMasks.Length > 0
                    ? "territory-overlap-or-territory-assignment"
                    : frontierCandidate ? "frontier-or-coordinate-offset" : "coastal-island-or-unrepresented-component";
                var probableCause = coveringOtherMasks.Length > 0
                    ? "point-covered-by-another-territory-mask; verify source mapping and political/geographic assignment"
                    : distanceMeters <= 100
                        ? "minor-coordinate-or-cartographic-precision-candidate"
                        : distanceMeters > 10000
                            ? "significant-coordinate-assignment-or-omitted-island-candidate"
                            : frontierCandidate
                                ? "frontier-coordinate-or-source-boundary-offset-candidate"
                                : "coastal-island-or-low-resolution-mask-candidate";
                var confidence = coveringOtherMasks.Length > 0 ? "high-for-overlap; cause-unresolved"
                    : distanceMeters <= 100 && frontierCandidate ? "medium-for-proximity; cause-unresolved"
                    : "low; requires geographic review";
                var proposedCorrection = coveringOtherMasks.Length > 0
                    ? "review GeoNames country/cc2, Natural Earth feature mapping and approved project territory rules; do not reassign automatically"
                    : distanceMeters <= 100 && frontierCandidate
                        ? "preserve source coordinates; compare authoritative point and boundary datasets before any controlled correction"
                        : "inspect island/coast coverage and original coordinate source; preserve city and quota; do not extend a mask automatically";

                rows.Add(new
                {
                    id = city.Id, name = city.Name,
                    territoryCode = code,
                    ownerCode = inventoryOwnerByCityId.TryGetValue(city.Id, out var owner) ? owner : code,
                    latitude = city.Lat, longitude = city.Lon, population = city.Population,
                    distanceMeters, distanceDegrees, distanceTier,
                    nearestPointOnExpectedMask = new[] { nearest.X, nearest.Y },
                    coveredByOtherTerritoryMasks = coveringOtherMasks,
                    nearestAlternativeTerritoryCode = nearestAlternativeCode,
                    nearestAlternativeDistanceMeters = double.IsFinite(nearestAlternativeMeters)
                        ? nearestAlternativeMeters : (double?)null,
                    frontierCandidate, coastalOrIslandCandidate = !frontierCandidate,
                    geographicContextCandidate = contextCandidate,
                    probableCause, proposedCorrection, confidence
                });
                if (scanned % 100 == 0)
                {
                    Console.WriteLine($"Phase 1.3: {label} inventory scanned {scanned:N0}/{cities.Count:N0}; outside={rows.Count:N0}; {timer.Elapsed.TotalSeconds:F1}s.");
                    File.WriteAllText(checkpointPath, JsonSerializer.Serialize(new
                    {
                        schema = "world-conquest.phase13-checkpoint.v1",
                        status = "running", stage = "off-mask-city-inventory", label,
                        scanned, totalCities = cities.Count, outsideCount = rows.Count,
                        partialCities = rows,
                        elapsedMilliseconds = total.ElapsedMilliseconds,
                        inventoryElapsedMilliseconds = timer.ElapsedMilliseconds,
                        processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
                    }));
                    if ((phase13TotalTimer ?? total).Elapsed > TimeSpan.FromMinutes(19))
                        throw new TimeoutException($"Phase 1.3 diagnostic budget reached during {label} city inventory; checkpoint saved at {checkpointPath}.");
                }
            }
            var buckets = rows.GroupBy(row => (string)row.GetType().GetProperty("distanceTier")!.GetValue(row)!)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            return (rows, timer.ElapsedMilliseconds, buckets);
        }

        var sourceTerritoryByCityId = graphCells.ToDictionary(
            cell => cell.GetProperty("id").GetInt64(),
            cell => cell.GetProperty("territoryCode").GetString() ?? "");
        var sourceOwnerCodeByCityId = graphCells.ToDictionary(
            cell => cell.GetProperty("id").GetInt64(),
            cell => cell.GetProperty("ownerCode").GetString() ?? cell.GetProperty("territoryCode").GetString() ?? "");
        var baselineInventory = BuildCityInventory(baselineMasks, sourceTerritoryByCityId,
            sourceOwnerCodeByCityId, "baseline 373-city");
        if (baselineInventory.Rows.Count != 373)
            throw new InvalidOperationException(
                $"Phase 1.3 reference inventory expected 373 source cities outside their masks; found {baselineInventory.Rows.Count}.");
        await SaveCheckpoint("off-mask-city-baseline-inventory-complete", new
        {
            outsideCount = baselineInventory.Rows.Count,
            bucketCounts = baselineInventory.BucketCounts,
            elapsedMilliseconds = baselineInventory.ElapsedMilliseconds
        });
        var correctedInventory = BuildCityInventory(masks, territoryByCityId, ownerCodeByCityId,
            "corrected-mask");
        var uncoveredCities = correctedInventory.Rows;
        var inventoryMilliseconds = baselineInventory.ElapsedMilliseconds + correctedInventory.ElapsedMilliseconds;
        await SaveCheckpoint("off-mask-city-inventory-complete", new
        {
            baselineOutsideCount = baselineInventory.Rows.Count,
            baselineBucketCounts = baselineInventory.BucketCounts,
            correctedOutsideCount = uncoveredCities.Count,
            correctedBucketCounts = correctedInventory.BucketCounts,
            elapsedMilliseconds = inventoryMilliseconds
        });

        var selected = cities
            .GroupBy(city => territoryByCityId[city.Id], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderBy(city => city.Id).ToList(),
                StringComparer.OrdinalIgnoreCase);
        var regenerationTimer = Stopwatch.StartNew();
        await SaveCheckpoint("voronoi-cell-regeneration-started", new { territoryCount = selected.Count, cityCount = cities.Count });
        var rawCells = BuildRawWorldCells(selected, masks);
        if (rawCells.Count != cities.Count)
            throw new InvalidOperationException($"Experimental Voronoi builder returned {rawCells.Count}/{cities.Count} cells.");
        var regenerationMilliseconds = regenerationTimer.ElapsedMilliseconds;
        await SaveCheckpoint("voronoi-cell-regeneration-complete", new { regeneratedCellCount = rawCells.Count, elapsedMilliseconds = regenerationMilliseconds });

        var phaseCells = new List<Phase13CellGeometry>(cities.Count);
        var experimentalCellPayload = new List<object>(cities.Count);
        var serializedInvalidIds = new List<long>();
        var serializedEmptyIds = new List<long>();
        var serializedComponentLossCount = 0;
        var serializedRingLossCount = 0;
        var serializationComponentChanges = new List<object>();
        var serializationRingChanges = new List<object>();
        var citySeedCoveredCount = 0;
        var cityById = cities.ToDictionary(city => city.Id);
        var serializationTimer = Stopwatch.StartNew();
        var serializationIndex = 0;
        foreach (var city in cities.OrderBy(city => city.Id))
        {
            serializationIndex++;
            if (serializationIndex % 1000 == 0)
            {
                Console.WriteLine($"Phase 1.3: serialized and validated {serializationIndex:N0}/{cities.Count:N0} cells; {serializationTimer.Elapsed.TotalSeconds:F1}s.");
                if (serializationIndex % 2000 == 0)
                    await SaveCheckpoint("cell-serialization-validation-in-progress", new
                    {
                        completedCells = serializationIndex, totalCells = cities.Count,
                        invalidCellCount = serializedInvalidIds.Count, emptyCellCount = serializedEmptyIds.Count,
                        elapsedMilliseconds = serializationTimer.ElapsedMilliseconds
                    });
            }
            var code = territoryByCityId[city.Id];
            var owner = ownerCodeByCityId.TryGetValue(city.Id, out var ownerCode) ? ownerCode : code;
            var raw = rawCells[city.Id];
            Geometry clipped;
            try { clipped = raw.Intersection(masks[code]); }
            catch { clipped = raw.Buffer(0).Intersection(masks[code].Buffer(0)); }
            if (!clipped.IsValid) clipped = clipped.Buffer(0);

            var preparedGeometry = GeometryToGeoJson(clipped);
            if (preparedGeometry is null)
            {
                serializedEmptyIds.Add(city.Id);
                experimentalCellPayload.Add(new
                {
                    id = city.Id, name = city.Name, country = city.Country,
                    territoryCode = code, ownerCode = owner,
                    lat = city.Lat, lon = city.Lon, population = city.Population,
                    geometry = (object?)null
                });
                continue;
            }

            var preparedElement = JsonSerializer.SerializeToElement(preparedGeometry);
            var roundTripped = ParseGeoJsonGeometry(preparedElement);
            if (roundTripped is null || roundTripped.IsEmpty)
                serializedEmptyIds.Add(city.Id);
            else if (!roundTripped.IsValid)
                serializedInvalidIds.Add(city.Id);

            var rawParts = new List<Polygon>();
            CollectPolygonParts(clipped, rawParts);
            var roundTrippedParts = new List<Polygon>();
            if (roundTripped is not null) CollectPolygonParts(roundTripped, roundTrippedParts);
            var rawRingCount = rawParts.Sum(polygon => polygon.NumInteriorRings);
            var roundTrippedRingCount = roundTrippedParts.Sum(polygon => polygon.NumInteriorRings);
            var componentsLost = Math.Max(0, rawParts.Count - roundTrippedParts.Count);
            var componentsAdded = Math.Max(0, roundTrippedParts.Count - rawParts.Count);
            var ringsLost = Math.Max(0, rawRingCount - roundTrippedRingCount);
            var ringsAdded = Math.Max(0, roundTrippedRingCount - rawRingCount);
            serializedComponentLossCount += componentsLost;
            serializedRingLossCount += ringsLost;
            if (componentsLost > 0 || componentsAdded > 0)
                serializationComponentChanges.Add(new
                {
                    cityId = city.Id, territoryCode = code,
                    rawComponentCount = rawParts.Count, serializedComponentCount = roundTrippedParts.Count,
                    componentsLost, componentsAdded
                });
            if (ringsLost > 0 || ringsAdded > 0)
                serializationRingChanges.Add(new
                {
                    cityId = city.Id, territoryCode = code,
                    rawInteriorRingCount = rawRingCount, serializedInteriorRingCount = roundTrippedRingCount,
                    ringsLost, ringsAdded
                });

            var seed = GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat));
            if (roundTripped is not null && roundTripped.Covers(seed)) citySeedCoveredCount++;
            var finalGeometry = roundTripped ?? GeometryFactory.CreatePolygon();
            var value = new Phase13CellGeometry(city, code, owner, finalGeometry);
            phaseCells.Add(value);
            experimentalCellPayload.Add(new
            {
                id = city.Id, name = city.Name, country = city.Country,
                territoryCode = code, ownerCode = owner,
                lat = city.Lat, lon = city.Lon, population = city.Population,
                geometry = preparedGeometry
            });
        }
        var serializationMilliseconds = serializationTimer.ElapsedMilliseconds;
        await SaveCheckpoint("cell-serialization-validation-complete", new
        {
            serializedCellCount = experimentalCellPayload.Count,
            serializedEmptyCellCount = serializedEmptyIds.Count,
            serializedInvalidCellCount = serializedInvalidIds.Count,
            componentLossCount = serializedComponentLossCount,
                componentGainCount = serializationComponentChanges.Sum(item =>
                    (int)item.GetType().GetProperty("componentsAdded")!.GetValue(item)!),
                componentChanges = serializationComponentChanges,
            interiorRingLossCount = serializedRingLossCount,
                interiorRingGainCount = serializationRingChanges.Sum(item =>
                    (int)item.GetType().GetProperty("ringsAdded")!.GetValue(item)!),
                interiorRingChanges = serializationRingChanges,
            seedCoveredCount = citySeedCoveredCount,
            elapsedMilliseconds = serializationMilliseconds
        });

        var cellTerritoryCoverageTimer = Stopwatch.StartNew();
        await SaveCheckpoint("per-territory-cell-coverage-started", new { territoryCount = masks.Count });
        var perTerritoryCellCoverage = new List<object>();
        foreach (var code in masks.Keys.OrderBy(code => code, StringComparer.Ordinal))
        {
            var items = phaseCells.Where(item => string.Equals(item.TerritoryCode, code, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Geometry).Where(geometry => !geometry.IsEmpty).ToArray();
            Geometry union = items.Length == 0 ? GeometryFactory.CreatePolygon() : UnaryUnionOp.Union(items);
            if (!union.IsValid) union = union.Buffer(0);
            var mask = masks[code];
            perTerritoryCellCoverage.Add(new
            {
                territoryCode = code,
                cellCount = selected[code].Count,
                emptyCellCount = selected[code].Count - items.Length,
                unionValid = union.IsValid,
                sourceMaskAreaKm2 = GeometryAreaKm2(mask),
                cellUnionAreaKm2 = GeometryAreaKm2(union),
                gainedAreaKm2 = GeometryAreaKm2(SafeDifference(union, mask)),
                lostAreaKm2 = GeometryAreaKm2(SafeDifference(mask, union)),
                symmetricDifferenceAreaKm2 = GeometryAreaKm2(SafeDifference(union, mask)) +
                    GeometryAreaKm2(SafeDifference(mask, union)),
                sourceComponents = CountPolygonParts(mask),
                cellUnionComponents = CountPolygonParts(union),
                sourceInteriorRings = CountInteriorRings(mask),
                cellUnionInteriorRings = CountInteriorRings(union)
            });
            if (perTerritoryCellCoverage.Count % 25 == 0)
                Console.WriteLine($"Phase 1.3: territory cell coverage {perTerritoryCellCoverage.Count}/{masks.Count}; {cellTerritoryCoverageTimer.Elapsed.TotalSeconds:F1}s.");
        }
        await SaveCheckpoint("per-territory-cell-coverage-complete", new
        {
            territoryCount = perTerritoryCellCoverage.Count,
            elapsedMilliseconds = cellTerritoryCoverageTimer.ElapsedMilliseconds
        });

        var sameTerritoryCellOverlapPairCount = 0;
        var sameTerritoryCellOverlapAreaKm2 = 0.0;
        var crossTerritoryCellOverlapPairCount = 0;
        var crossTerritoryCellOverlapAreaKm2 = 0.0;
        var cellOverlapIntersectionExceptionCount = 0;
        var cellOverlapIntersectionExceptionSamples = new List<object>();
        var overlapDiagnostics = new List<object>();
        var cellIndex = new STRtree<int>();
        for (var i = 0; i < phaseCells.Count; i++)
            if (!phaseCells[i].Geometry.IsEmpty)
                cellIndex.Insert(phaseCells[i].Geometry.EnvelopeInternal, i);
        cellIndex.Build();
        var cellOverlapTimer = Stopwatch.StartNew();
        for (var i = 0; i < phaseCells.Count; i++)
        {
            var a = phaseCells[i].Geometry;
            if (a.IsEmpty) continue;
            foreach (var j in cellIndex.Query(a.EnvelopeInternal).Where(j => j > i))
            {
                var b = phaseCells[j].Geometry;
                try
                {
                    var overlap = a.Intersection(b);
                    if (!overlap.IsEmpty && overlap.Area > 1e-14)
                    {
                        var areaKm2 = GeometryAreaKm2(overlap);
                        var sameTerritory = string.Equals(phaseCells[i].TerritoryCode,
                            phaseCells[j].TerritoryCode, StringComparison.OrdinalIgnoreCase);
                        if (sameTerritory)
                        {
                            sameTerritoryCellOverlapPairCount++;
                            sameTerritoryCellOverlapAreaKm2 += areaKm2;
                        }
                        else
                        {
                            crossTerritoryCellOverlapPairCount++;
                            crossTerritoryCellOverlapAreaKm2 += areaKm2;
                    }
                        if (areaKm2 > 0.01 || overlapDiagnostics.Count < 100)
                            overlapDiagnostics.Add(new
                            {
                                cellA = phaseCells[i].City.Id,
                                cellB = phaseCells[j].City.Id,
                                territoryA = phaseCells[i].TerritoryCode,
                                territoryB = phaseCells[j].TerritoryCode,
                                sameTerritory,
                                areaKm2
                            });
                    }
                }
                catch (Exception error)
                {
                    cellOverlapIntersectionExceptionCount++;
                    if (cellOverlapIntersectionExceptionSamples.Count < 100)
                        cellOverlapIntersectionExceptionSamples.Add(new
                        {
                            cellA = phaseCells[i].City.Id, cellB = phaseCells[j].City.Id,
                            territoryA = phaseCells[i].TerritoryCode, territoryB = phaseCells[j].TerritoryCode,
                            error = error.Message
                        });
                }
            }
            if (i > 0 && i % 1000 == 0)
            {
                Console.WriteLine($"Phase 1.3: cell overlap audit {i:N0}/{phaseCells.Count:N0}; {cellOverlapTimer.Elapsed.TotalSeconds:F1}s.");
                await SaveCheckpoint("cell-overlap-audit-in-progress", new
                {
                    completedCells = i, totalCells = phaseCells.Count,
                    sameTerritoryPairCount = sameTerritoryCellOverlapPairCount,
                    crossTerritoryPairCount = crossTerritoryCellOverlapPairCount,
                    elapsedMilliseconds = cellOverlapTimer.ElapsedMilliseconds
                });
            }
        }

        await SaveCheckpoint("cell-overlap-audit-complete", new
        {
            sameTerritoryPairCount = sameTerritoryCellOverlapPairCount,
            sameTerritoryAreaKm2 = sameTerritoryCellOverlapAreaKm2,
            crossTerritoryPairCount = crossTerritoryCellOverlapPairCount,
            crossTerritoryAreaKm2 = crossTerritoryCellOverlapAreaKm2,
            intersectionExceptionCount = cellOverlapIntersectionExceptionCount,
            intersectionExceptionSamples = cellOverlapIntersectionExceptionSamples,
            elapsedMilliseconds = cellOverlapTimer.ElapsedMilliseconds
        });

        var reconstructedAdjacencyPairs = new HashSet<(long A, long B)>();
        var exactCellAdjacencyPairs = new HashSet<(long A, long B)>();
        var toleranceOnlyCellAdjacencyPairs = new HashSet<(long A, long B)>();
        var cellAdjacencyIntersectionExceptionCount = 0;
        var cellAdjacencyIntersectionExceptionSamples = new List<object>();
        var cellAdjacencyTimer = Stopwatch.StartNew();
        for (var i = 0; i < phaseCells.Count; i++)
        {
            var a = phaseCells[i].Geometry;
            if (a.IsEmpty) continue;
            foreach (var j in cellIndex.Query(a.EnvelopeInternal).Where(j => j > i))
            {
                var b = phaseCells[j].Geometry;
                if (b.IsEmpty) continue;
                var idA = phaseCells[i].City.Id;
                var idB = phaseCells[j].City.Id;
                var pair = idA <= idB ? (idA, idB) : (idB, idA);
                var exact = false;
                try
                {
                    var shared = a.Boundary.Intersection(b.Boundary);
                    exact = shared.Length > 1e-6;
                }
                catch (Exception error)
                {
                    cellAdjacencyIntersectionExceptionCount++;
                    if (cellAdjacencyIntersectionExceptionSamples.Count < 100)
                        cellAdjacencyIntersectionExceptionSamples.Add(new
                        {
                            cellA = idA, cellB = idB,
                            territoryA = phaseCells[i].TerritoryCode,
                            territoryB = phaseCells[j].TerritoryCode,
                            error = error.Message
                        });
                }
                if (exact)
                {
                    exactCellAdjacencyPairs.Add(pair);
                    reconstructedAdjacencyPairs.Add(pair);
                }
                else if (ShareBoundarySegment(a, b))
                {
                    toleranceOnlyCellAdjacencyPairs.Add(pair);
                    reconstructedAdjacencyPairs.Add(pair);
                }
            }
            if (i > 0 && i % 1000 == 0)
            {
                Console.WriteLine($"Phase 1.3: regenerated cell adjacency {i:N0}/{phaseCells.Count:N0}; {cellAdjacencyTimer.Elapsed.TotalSeconds:F1}s.");
                await SaveCheckpoint("regenerated-cell-adjacency-in-progress", new
                {
                    completedCells = i, totalCells = phaseCells.Count,
                    exactAdjacencyPairs = exactCellAdjacencyPairs.Count,
                    toleranceOnlyAdjacencyPairs = toleranceOnlyCellAdjacencyPairs.Count,
                    intersectionExceptionCount = cellAdjacencyIntersectionExceptionCount,
                    elapsedMilliseconds = cellAdjacencyTimer.ElapsedMilliseconds
                });
            }
        }
        var cellAdjacencyMilliseconds = cellAdjacencyTimer.ElapsedMilliseconds;

        var sourceEdgeSet = sourceEdges
            .Select(pair => pair.A <= pair.B ? (pair.A, pair.B) : (pair.B, pair.A))
            .ToHashSet();
        var lostCellAdjacencies = sourceEdgeSet.Except(reconstructedAdjacencyPairs).OrderBy(pair => pair.Item1).ThenBy(pair => pair.Item2)
            .Select(pair => new { a = pair.Item1, b = pair.Item2 }).ToArray();
        var addedCellAdjacencies = reconstructedAdjacencyPairs.Except(sourceEdgeSet).OrderBy(pair => pair.Item1).ThenBy(pair => pair.Item2)
            .Select(pair => new { a = pair.Item1, b = pair.Item2 }).ToArray();

        Console.WriteLine($"Phase 1.3: serialized cell validation and adjacency complete; invalid={serializedInvalidIds.Count}, empty={serializedEmptyIds.Count}, sourceEdges={sourceEdgeSet.Count}, exact={exactCellAdjacencyPairs.Count}, toleranceOnly={toleranceOnlyCellAdjacencyPairs.Count}; {total.Elapsed.TotalSeconds:F1}s.");

        object? ToVisualGeoJson(Geometry geometry)
        {
            if (geometry.IsEmpty) return null;
            if (geometry is Polygon || geometry is MultiPolygon)
                return GeometryToGeoJson(geometry);
            var lines = new List<LineString>();
            void CollectLines(Geometry item)
            {
                if (item.IsEmpty) return;
                if (item is LineString line) { lines.Add(line); return; }
                if (item is not GeometryCollection collection) return;
                for (var i = 0; i < collection.NumGeometries; i++) CollectLines(collection.GetGeometryN(i));
            }
            CollectLines(geometry);
            object Coordinates(LineString line) => line.Coordinates.Select(point => new[] { point.X, point.Y }).ToArray();
            if (lines.Count == 1) return new { type = "LineString", coordinates = Coordinates(lines[0]) };
            if (lines.Count > 1) return new { type = "MultiLineString", coordinates = lines.Select(Coordinates).ToArray() };
            if (geometry is Point point) return new { type = "Point", coordinates = new[] { point.X, point.Y } };
            if (geometry is MultiPoint multiPoint)
                return new { type = "MultiPoint", coordinates = Enumerable.Range(0, multiPoint.NumGeometries)
                    .Select(index => new[] { multiPoint.GetGeometryN(index).Coordinate.X, multiPoint.GetGeometryN(index).Coordinate.Y }).ToArray() };
            return null;
        }

        object Feature(string layer, Geometry geometry, Dictionary<string, object?>? properties = null)
        {
            var data = properties is null
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                : new Dictionary<string, object?>(properties, StringComparer.Ordinal);
            data["layer"] = layer;
            return new { type = "Feature", properties = data, geometry = ToVisualGeoJson(geometry) };
        }

        var territoryFeatures = new List<object>();
        foreach (var item in publishedTerritories.OrderBy(item => item.Key, StringComparer.Ordinal))
            territoryFeatures.Add(Feature("published-source-territory", item.Value,
                new Dictionary<string, object?> { ["territoryCode"] = item.Key }));
        foreach (var item in baselineMasks.OrderBy(item => item.Key, StringComparer.Ordinal))
            territoryFeatures.Add(Feature("baseline-mask", item.Value,
                new Dictionary<string, object?> { ["territoryCode"] = item.Key }));
        foreach (var item in masks.OrderBy(item => item.Key, StringComparer.Ordinal))
            territoryFeatures.Add(Feature("experimental-mask", item.Value,
                new Dictionary<string, object?> { ["territoryCode"] = item.Key }));
        foreach (var item in rebuiltTerritories.OrderBy(item => item.Key, StringComparer.Ordinal))
            territoryFeatures.Add(Feature("method-b-reconstructed-territory", item.Value,
                new Dictionary<string, object?> { ["territoryCode"] = item.Key }));

        var maskCorrectionRows = new List<object>();
        foreach (var code in masks.Keys.OrderBy(code => code, StringComparer.Ordinal))
        {
            if (!baselineMasks.TryGetValue(code, out var baseline)) continue;
            var corrected = masks[code];
            var gained = SafeDifference(corrected, baseline);
            var lost = SafeDifference(baseline, corrected);
            var gainedArea = GeometryAreaKm2(gained);
            var lostArea = GeometryAreaKm2(lost);
            maskCorrectionRows.Add(new { territoryCode = code, gainedAreaKm2 = gainedArea, lostAreaKm2 = lostArea });
            if (gainedArea > 0.000001)
                territoryFeatures.Add(Feature("surface-gained", gained,
                    new Dictionary<string, object?> { ["territoryCode"] = code, ["areaKm2"] = gainedArea, ["comparison"] = "corrected-minus-baseline" }));
            if (lostArea > 0.000001)
                territoryFeatures.Add(Feature("surface-lost", lost,
                    new Dictionary<string, object?> { ["territoryCode"] = code, ["areaKm2"] = lostArea, ["comparison"] = "baseline-minus-corrected" }));

            var methodBGained = SafeDifference(rebuiltTerritories[code], corrected);
            var methodBLost = SafeDifference(corrected, rebuiltTerritories[code]);
            var methodBGainedArea = GeometryAreaKm2(methodBGained);
            var methodBLostArea = GeometryAreaKm2(methodBLost);
            if (methodBGainedArea > 0.000001)
                territoryFeatures.Add(Feature("surface-gained", methodBGained,
                    new Dictionary<string, object?> { ["territoryCode"] = code, ["areaKm2"] = methodBGainedArea, ["comparison"] = "method-b-minus-mask" }));
            if (methodBLostArea > 0.000001)
                territoryFeatures.Add(Feature("surface-lost", methodBLost,
                    new Dictionary<string, object?> { ["territoryCode"] = code, ["areaKm2"] = methodBLostArea, ["comparison"] = "mask-minus-method-b" }));
        }
        var territoryGeoJson = JsonSerializer.Serialize(new
        {
            type = "FeatureCollection",
            metadata = new { variant, graphSha256, generatedAtUtc = DateTime.UtcNow, layers = new[]
                { "published-source-territory", "baseline-mask", "experimental-mask", "method-b-reconstructed-territory", "surface-gained", "surface-lost" } },
            features = territoryFeatures
        }, new JsonSerializerOptions { WriteIndented = false });
        var territoryPath = Path.Combine(outDir, "global-frontier-inspection-territories.geojson");
        await File.WriteAllTextAsync(territoryPath, territoryGeoJson);

        var topologyFeatures = new List<object>();
        var territorialTopologyTimer = Stopwatch.StartNew();
        var territorialAdjacencyIntersectionExceptionCount = 0;
        var territorialAdjacencyIntersectionExceptionSamples = new List<string>();
        var sourceMaskUnion = UnaryUnionOp.Union(masks.Values.ToArray());
        var rebuiltMaskUnion = UnaryUnionOp.Union(rebuiltTerritories.Values.ToArray());
        var sourceMaskCoastline = sourceMaskUnion.Boundary;
        var rebuiltMaskCoastline = rebuiltMaskUnion.Boundary;
        foreach (var line in EnumerateLines(sourceMaskUnion.Boundary))
            topologyFeatures.Add(Feature("coastline", line, new Dictionary<string, object?> { ["version"] = "experimental-mask" }));
        foreach (var line in EnumerateLines(rebuiltMaskUnion.Boundary))
            topologyFeatures.Add(Feature("coastline", line, new Dictionary<string, object?> { ["version"] = "method-b" }));
        var territorialAdjacencies = new List<string>();
        var toleranceAdjacencies = new List<string>();
        var maskValues = masks.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        for (var i = 0; i < maskValues.Length; i++)
        for (var j = i + 1; j < maskValues.Length; j++)
        {
            if (!maskValues[i].Value.EnvelopeInternal.Intersects(maskValues[j].Value.EnvelopeInternal)) continue;
            Geometry shared;
            try { shared = maskValues[i].Value.Boundary.Intersection(maskValues[j].Value.Boundary); }
            catch
            {
                territorialAdjacencyIntersectionExceptionCount++;
                if (territorialAdjacencyIntersectionExceptionSamples.Count < 100)
                    territorialAdjacencyIntersectionExceptionSamples.Add(maskValues[i].Key + "-" + maskValues[j].Key);
                continue;
            }
            var length = EnumerateLines(shared).Sum(line => line.Length);
            var key = maskValues[i].Key + "-" + maskValues[j].Key;
            if (length > 1e-6)
            {
                territorialAdjacencies.Add(key);
                topologyFeatures.Add(Feature("shared-border", shared, new Dictionary<string, object?>
                {
                    ["territoryA"] = maskValues[i].Key, ["territoryB"] = maskValues[j].Key,
                    ["exact"] = true, ["lengthDegrees"] = length
                }));
            }
            else if (ShareBoundarySegment(maskValues[i].Value, maskValues[j].Value))
            {
                toleranceAdjacencies.Add(key);
                var nearest = DistanceOp.NearestPoints(maskValues[i].Value.Boundary, maskValues[j].Value.Boundary);
                var connector = nearest.Length > 1 ? GeometryFactory.CreateLineString(nearest) : shared;
                topologyFeatures.Add(Feature("tolerance-only-adjacency", connector, new Dictionary<string, object?>
                {
                    ["territoryA"] = maskValues[i].Key, ["territoryB"] = maskValues[j].Key, ["exact"] = false,
                    ["category"] = "tolerance-adjacency", ["severity"] = "low"
                }));
            }
        }
        var reconstructedTerritorialAdjacencies = new List<string>();
        var reconstructedToleranceAdjacencies = new List<string>();
        var rebuiltValues = rebuiltTerritories.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        for (var i = 0; i < rebuiltValues.Length; i++)
        for (var j = i + 1; j < rebuiltValues.Length; j++)
        {
            if (!rebuiltValues[i].Value.EnvelopeInternal.Intersects(rebuiltValues[j].Value.EnvelopeInternal)) continue;
            Geometry shared;
            try { shared = rebuiltValues[i].Value.Boundary.Intersection(rebuiltValues[j].Value.Boundary); }
            catch
            {
                territorialAdjacencyIntersectionExceptionCount++;
                if (territorialAdjacencyIntersectionExceptionSamples.Count < 100)
                    territorialAdjacencyIntersectionExceptionSamples.Add("method-B:" + rebuiltValues[i].Key + "-" + rebuiltValues[j].Key);
                continue;
            }
            var length = EnumerateLines(shared).Sum(line => line.Length);
            var key = rebuiltValues[i].Key + "-" + rebuiltValues[j].Key;
            if (length > 1e-6)
            {
                reconstructedTerritorialAdjacencies.Add(key);
                topologyFeatures.Add(Feature("reconstructed-shared-border", shared, new Dictionary<string, object?>
                {
                    ["territoryA"] = rebuiltValues[i].Key, ["territoryB"] = rebuiltValues[j].Key,
                    ["exact"] = true, ["lengthDegrees"] = length
                }));
            }
            else if (ShareBoundarySegment(rebuiltValues[i].Value, rebuiltValues[j].Value))
            {
                reconstructedToleranceAdjacencies.Add(key);
                var nearest = DistanceOp.NearestPoints(rebuiltValues[i].Value.Boundary, rebuiltValues[j].Value.Boundary);
                var connector = nearest.Length > 1 ? GeometryFactory.CreateLineString(nearest) : shared;
                topologyFeatures.Add(Feature("reconstructed-tolerance-only-adjacency", connector,
                    new Dictionary<string, object?>
                    {
                        ["territoryA"] = rebuiltValues[i].Key, ["territoryB"] = rebuiltValues[j].Key,
                        ["exact"] = false
                    }));
            }
        }
        var sourceTerritoryAdjacencySet = territorialAdjacencies.Concat(toleranceAdjacencies)
            .ToHashSet(StringComparer.Ordinal);
        var reconstructedTerritoryAdjacencySet = reconstructedTerritorialAdjacencies.Concat(reconstructedToleranceAdjacencies)
            .ToHashSet(StringComparer.Ordinal);
        var lostTerritoryAdjacencies = sourceTerritoryAdjacencySet.Except(reconstructedTerritoryAdjacencySet, StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var addedTerritoryAdjacencies = reconstructedTerritoryAdjacencySet.Except(sourceTerritoryAdjacencySet, StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var correctedMaskAdjacencySet = territorialAdjacencies.Concat(toleranceAdjacencies)
            .ToHashSet(StringComparer.Ordinal);
        var lostHistoricalAdjacencies = publishedTerritoryAdjacencies.Except(correctedMaskAdjacencySet, StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var addedHistoricalAdjacencies = correctedMaskAdjacencySet.Except(publishedTerritoryAdjacencies, StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var historicalPairCellEdgeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var edge in sourceEdges)
        {
            if (!sourceTerritoryByCityId.TryGetValue(edge.A, out var territoryA) ||
                !sourceTerritoryByCityId.TryGetValue(edge.B, out var territoryB) ||
                string.Equals(territoryA, territoryB, StringComparison.OrdinalIgnoreCase)) continue;
            var pairKey = string.CompareOrdinal(territoryA, territoryB) <= 0
                ? territoryA + "-" + territoryB : territoryB + "-" + territoryA;
            historicalPairCellEdgeCounts[pairKey] = historicalPairCellEdgeCounts.GetValueOrDefault(pairKey) + 1;
        }
        var exactMaskSet = territorialAdjacencies.ToHashSet(StringComparer.Ordinal);
        var historicalAdjacencyReview = new List<object>();
        foreach (var key in publishedTerritoryAdjacencies.OrderBy(value => value, StringComparer.Ordinal))
        {
            var codes = key.Split('-', 2);
            if (codes.Length != 2 || !baselineMasks.TryGetValue(codes[0], out var baselineA) ||
                !baselineMasks.TryGetValue(codes[1], out var baselineB) ||
                !masks.TryGetValue(codes[0], out var correctedA) || !masks.TryGetValue(codes[1], out var correctedB))
                continue;
            var baselineExact = BaselineMaskAdjacency(baselineA, baselineB);
            var correctedExact = exactMaskSet.Contains(key);
            var sourceEdgeCount = historicalPairCellEdgeCounts.GetValueOrDefault(key);
            var nearest = DistanceOp.NearestPoints(baselineA.Boundary, baselineB.Boundary);
            var gapMeters = nearest.Length > 1 ? HaversineMeters(nearest[0], nearest[1]) : (double?)null;
            var correctedToleranceOnly = toleranceAdjacencies.Contains(key, StringComparer.Ordinal);
            var methodBExact = reconstructedTerritorialAdjacencies.Contains(key, StringComparer.Ordinal);
            var methodBToleranceOnly = reconstructedToleranceAdjacencies.Contains(key, StringComparer.Ordinal);
            var status = correctedExact ? "retained-exact" : correctedToleranceOnly ? "retained-tolerance-only" : baselineExact
                ? "removed-by-experimental-mask-correction" : "published-cell-graph-only-no-baseline-mask-contact";
            historicalAdjacencyReview.Add(new
            {
                pair = key, sourceCellEdgeCount = sourceEdgeCount,
                baselineMaskExact = baselineExact, correctedMaskExact = correctedExact,
                correctedMaskToleranceOnly = correctedToleranceOnly,
                methodBExact, methodBToleranceOnly,
                baselineNearestBoundaryGapMeters = gapMeters,
                nearestBaselineBoundaryPoints = nearest.Length > 1
                    ? new[] { new[] { nearest[0].X, nearest[0].Y }, new[] { nearest[1].X, nearest[1].Y } }
                    : null,
                status,
                confidence = baselineExact || correctedExact ? "high-for-geometry-status" : "distance-is-descriptive; physical legitimacy requires map review"
            });
            if (correctedExact || correctedToleranceOnly) continue;
            var connector = nearest.Length > 1 ? GeometryFactory.CreateLineString(nearest) : baselineA.Boundary;
            topologyFeatures.Add(Feature("removed-published-adjacency", connector,
                new Dictionary<string, object?>
                {
                    ["territoryA"] = codes[0], ["territoryB"] = codes[1],
                    ["pair"] = key, ["sourceCellEdgeCount"] = sourceEdgeCount,
                    ["baselineMaskExact"] = baselineExact, ["gapMeters"] = gapMeters,
                    ["category"] = "adjacency-delta", ["severity"] = "medium"
                }));
        }

        bool BaselineMaskAdjacency(Geometry a, Geometry b)
        {
            if (!a.EnvelopeInternal.Intersects(b.EnvelopeInternal)) return false;
            try
            {
                return EnumerateLines(a.Boundary.Intersection(b.Boundary)).Sum(line => line.Length) > 1e-6;
            }
            catch { return false; }
        }

        foreach (var key in addedHistoricalAdjacencies)
        {
            var codes = key.Split('-', 2);
            if (codes.Length != 2 || !masks.TryGetValue(codes[0], out var a) || !masks.TryGetValue(codes[1], out var b)) continue;
            var nearest = DistanceOp.NearestPoints(a.Boundary, b.Boundary);
            var connector = nearest.Length > 1 ? GeometryFactory.CreateLineString(nearest) : a.Boundary;
            topologyFeatures.Add(Feature("added-experimental-adjacency", connector,
                new Dictionary<string, object?>
                {
                    ["territoryA"] = codes[0], ["territoryB"] = codes[1], ["pair"] = key,
                    ["category"] = "adjacency-delta", ["severity"] = "medium"
                }));
        }
        foreach (var polygon in masks.SelectMany(item => EnumeratePolygons(item.Value).Select(polygon => (item.Key, polygon))))
        for (var ringIndex = 0; ringIndex < polygon.polygon.NumInteriorRings; ringIndex++)
            topologyFeatures.Add(Feature("interior-ring", polygon.polygon.GetInteriorRingN(ringIndex),
                new Dictionary<string, object?> { ["territoryCode"] = polygon.Key, ["ringIndex"] = ringIndex }));
        var territorialTopologyMilliseconds = territorialTopologyTimer.ElapsedMilliseconds;
        await SaveCheckpoint("territorial-adjacency-and-coastline-audit-complete", new
        {
            exactMaskAdjacencies = territorialAdjacencies.Count,
            toleranceMaskAdjacencies = toleranceAdjacencies.Count,
            exactMethodBAdjacencies = reconstructedTerritorialAdjacencies.Count,
            toleranceMethodBAdjacencies = reconstructedToleranceAdjacencies.Count,
            intersectionExceptionCount = territorialAdjacencyIntersectionExceptionCount,
            elapsedMilliseconds = territorialTopologyMilliseconds
        });
        var topologyPath = Path.Combine(outDir, "global-frontier-inspection-topology.geojson");
        await File.WriteAllTextAsync(topologyPath, JsonSerializer.Serialize(new
        {
            type = "FeatureCollection",
            metadata = new
            {
                variant, graphSha256, exactAdjacencyThresholdDegrees = 1e-6, generatedAtUtc = DateTime.UtcNow,
                exactMaskAdjacencies = territorialAdjacencies.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                toleranceOnlyMaskAdjacencies = toleranceAdjacencies.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                exactMethodBAdjacencies = reconstructedTerritorialAdjacencies.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                toleranceOnlyMethodBAdjacencies = reconstructedToleranceAdjacencies.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                historicalAdjacencies = publishedTerritoryAdjacencies,
                lostFromPublishedGraph = lostHistoricalAdjacencies,
                addedVsPublishedGraph = addedHistoricalAdjacencies,
                historicalAdjacencyReview,
                territorialAdjacencyIntersectionExceptionCount,
                territorialAdjacencyIntersectionExceptionSamples,
                lostTerritoryAdjacencies, addedTerritoryAdjacencies,
                coastlineDifferenceKm = LengthKm(sourceMaskCoastline.SymmetricDifference(rebuiltMaskCoastline))
            },
            features = topologyFeatures
        }));

        var experimentalGraph = new
        {
            schema = "world-conquest.experimental-geographic-graph.v1",
            generatedAtUtc = DateTime.UtcNow,
            variant,
            sourceGraphSha256 = graphSha256,
            cells = experimentalCellPayload,
            edges = reconstructedAdjacencyPairs.OrderBy(pair => pair.A).ThenBy(pair => pair.B).Select(pair =>
            {
                var cityA = cityById[pair.A];
                var cityB = cityById[pair.B];
                var ownerA = ownerCodeByCityId.TryGetValue(pair.A, out var oa) ? oa : territoryByCityId[pair.A];
                var ownerB = ownerCodeByCityId.TryGetValue(pair.B, out var ob) ? ob : territoryByCityId[pair.B];
                return new
                {
                    a = pair.A, b = pair.B,
                    foreign = !string.Equals(ownerA, ownerB, StringComparison.OrdinalIgnoreCase),
                    aOwner = ownerA, bOwner = ownerB,
                    territoryA = territoryByCityId[pair.A], territoryB = territoryByCityId[pair.B],
                    km = Math.Round(Geo.Km(cityA, cityB), 1)
                };
            }).ToArray()
        };
        var experimentalGraphPath = Path.Combine(outDir, "global-frontier-experimental-voronoi-graph.json");
        await File.WriteAllTextAsync(experimentalGraphPath,
            JsonSerializer.Serialize(experimentalGraph, new JsonSerializerOptions { WriteIndented = false }));

        var outsideCitiesPath = Path.Combine(outDir, "global-frontier-city-mask-inventory.json");
        await File.WriteAllTextAsync(outsideCitiesPath,
            JsonSerializer.Serialize(new
            {
                schema = "world-conquest.city-mask-inventory.v1",
                generatedAtUtc = DateTime.UtcNow,
                variant,
                sourceGraphSha256 = graphSha256,
                distanceBuckets = new[] { "0-10m", "10-100m", "100m-1km", "1-10km", ">10km" },
                totalOutsideExpectedMask = uncoveredCities.Count,
                cities = uncoveredCities
            }, new JsonSerializerOptions { WriteIndented = true }));
        var outsideCitiesBeforePath = Path.Combine(outDir, "global-frontier-city-mask-inventory-before.json");
        await File.WriteAllTextAsync(outsideCitiesBeforePath,
            JsonSerializer.Serialize(new
            {
                schema = "world-conquest.city-mask-inventory.v1",
                generatedAtUtc = DateTime.UtcNow,
                variant = "baseline-no-POSTAL-Crimea-exclusive-from-RU",
                sourceGraphSha256 = graphSha256,
                distanceBuckets = new[] { "0-10m", "10-100m", "100m-1km", "1-10km", ">10km" },
                totalOutsideExpectedMask = baselineInventory.Rows.Count,
                cities = baselineInventory.Rows
            }, new JsonSerializerOptions { WriteIndented = true }));

        string CsvValue(object? value)
        {
            var text = value switch
            {
                null => "",
                string textValue => textValue,
                bool boolean => boolean ? "true" : "false",
                double number => number.ToString("R", CultureInfo.InvariantCulture),
                float number => number.ToString("R", CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
            };
            return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }
        var inventoryCsvPath = Path.Combine(outDir, "global-frontier-city-mask-inventory.csv");
        var inventoryFields = new[]
        {
            "id", "name", "territoryCode", "ownerCode", "latitude", "longitude", "population",
            "distanceMeters", "distanceDegrees", "distanceTier", "nearestPointOnExpectedMask",
            "coveredByOtherTerritoryMasks", "nearestAlternativeTerritoryCode", "nearestAlternativeDistanceMeters",
            "frontierCandidate", "coastalOrIslandCandidate", "geographicContextCandidate",
            "probableCause", "proposedCorrection", "confidence"
        };
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(",", inventoryFields));
        foreach (var row in uncoveredCities)
        {
            var rowElement = JsonSerializer.SerializeToElement(row);
            csv.AppendLine(string.Join(",", inventoryFields.Select(field =>
                CsvValue(rowElement.TryGetProperty(field, out var value) ? value.ToString() : ""))));
        }
        await File.WriteAllTextAsync(inventoryCsvPath, csv.ToString());

        var inventoryBeforeCsvPath = Path.Combine(outDir, "global-frontier-city-mask-inventory-before.csv");
        var beforeCsv = new StringBuilder();
        beforeCsv.AppendLine(string.Join(",", inventoryFields));
        foreach (var row in baselineInventory.Rows)
        {
            var rowElement = JsonSerializer.SerializeToElement(row);
            beforeCsv.AppendLine(string.Join(",", inventoryFields.Select(field =>
                CsvValue(rowElement.TryGetProperty(field, out var value) ? value.ToString() : ""))));
        }
        await File.WriteAllTextAsync(inventoryBeforeCsvPath, beforeCsv.ToString());

        var diagnostics = new List<object>();
        var phaseCellsById = phaseCells.ToDictionary(item => item.City.Id);
        var orderedMasks = masks.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        var territoryMaskOverlapPairCount = 0;
        var territoryMaskPairwiseOverlapAreaKm2 = 0.0;
        for (var i = 0; i < orderedMasks.Length; i++)
        for (var j = i + 1; j < orderedMasks.Length; j++)
        {
            if (!orderedMasks[i].Value.EnvelopeInternal.Intersects(orderedMasks[j].Value.EnvelopeInternal)) continue;
            Geometry overlap;
            try { overlap = orderedMasks[i].Value.Intersection(orderedMasks[j].Value); }
            catch { continue; }
            if (overlap.IsEmpty || overlap.Area <= 0) continue;
            var overlapAreaKm2 = GeometryAreaKm2(overlap);
            territoryMaskOverlapPairCount++;
            territoryMaskPairwiseOverlapAreaKm2 += overlapAreaKm2;
            diagnostics.Add(Feature("territory-overlap", overlap, new Dictionary<string, object?>
            {
                ["territoryA"] = orderedMasks[i].Key,
                ["territoryB"] = orderedMasks[j].Key,
                ["areaKm2"] = overlapAreaKm2,
                ["category"] = "mask-overlap",
                ["severity"] = overlapAreaKm2 >= 10000 ? "critical" : overlapAreaKm2 >= 1 ? "high" : "low"
            }));
        }

        diagnostics.AddRange(overlapDiagnostics.Select(row =>
        {
            var cellA = (long)row.GetType().GetProperty("cellA")!.GetValue(row)!;
            var cellB = (long)row.GetType().GetProperty("cellB")!.GetValue(row)!;
            var pair = new Dictionary<long, Phase13CellGeometry>
            {
                [cellA] = phaseCellsById[cellA],
                [cellB] = phaseCellsById[cellB]
            };
            var geometry = pair[cellA].Geometry.Intersection(pair[cellB].Geometry);
            var sameTerritory = (bool)row.GetType().GetProperty("sameTerritory")!.GetValue(row)!;
            var areaKm2 = (double)row.GetType().GetProperty("areaKm2")!.GetValue(row)!;
            return Feature("cell-overlap", geometry, new Dictionary<string, object?>
            {
                ["cellA"] = cellA, ["cellB"] = cellB, ["sameTerritory"] = sameTerritory,
                ["territoryA"] = pair[cellA].TerritoryCode, ["territoryB"] = pair[cellB].TerritoryCode,
                ["areaKm2"] = areaKm2,
                ["category"] = "cell-overlap",
                ["severity"] = areaKm2 >= 10000 ? "critical" : areaKm2 >= 100 ? "high" : "low"
            });
        }));

        var sourceOutsideComponents = new List<(double AreaKm2, object Feature)>();
        var sourceOutsideTimer = Stopwatch.StartNew();
        var preparedBaselineMasks = baselineMasks.ToDictionary(item => item.Key,
            item => NetTopologySuite.Geometries.Prepared.PreparedGeometryFactory.Prepare(item.Value),
            StringComparer.OrdinalIgnoreCase);
        var sourceCellIndex = 0;
        foreach (var cell in graphCells)
        {
            sourceCellIndex++;
            if (sourceCellIndex % 500 == 0)
            {
                Console.WriteLine($"Phase 1.3: source-cell component audit {sourceCellIndex:N0}/{graphCells.Length:N0}; " +
                    $"large components={sourceOutsideComponents.Count:N0}; {sourceOutsideTimer.Elapsed.TotalSeconds:F1}s.");
                File.WriteAllText(checkpointPath, JsonSerializer.Serialize(new
                {
                    schema = "world-conquest.phase13-checkpoint.v1", status = "running",
                    stage = "published-cell-off-mask-components", scanned = sourceCellIndex,
                    totalCells = graphCells.Length, largeComponents = sourceOutsideComponents.Count,
                    elapsedMilliseconds = total.ElapsedMilliseconds,
                    stageElapsedMilliseconds = sourceOutsideTimer.ElapsedMilliseconds,
                    processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
                }));
                if ((phase13TotalTimer ?? total).Elapsed > TimeSpan.FromMinutes(19))
                    throw new TimeoutException($"Phase 1.3 diagnostic budget reached during published-cell component audit; checkpoint saved at {checkpointPath}.");
            }
            var cellId = cell.GetProperty("id").GetInt64();
            var code = cell.GetProperty("territoryCode").GetString() ?? "";
            if (!baselineMasks.TryGetValue(code, out var expectedMask)) continue;
            var geometry = sourceGeometryById[cellId];
            if (!geometry.IsValid) continue;
            if (preparedBaselineMasks[code].Covers(geometry)) continue;
            var outside = SafeDifference(geometry, expectedMask);
            foreach (var component in EnumeratePolygons(outside))
            {
                var areaKm2 = GeometryAreaKm2(component);
                if (areaKm2 < 1) continue;
                sourceOutsideComponents.Add((areaKm2, Feature("off-mask-cell-component", component,
                    new Dictionary<string, object?>
                    {
                        ["id"] = cellId, ["name"] = cell.GetProperty("name").GetString(),
                        ["territoryCode"] = code, ["ownerCode"] = cell.GetProperty("ownerCode").GetString(),
                        ["areaKm2"] = areaKm2, ["referenceMask"] = "baseline-mask", ["displayCap"] = 100,
                        ["category"] = "off-mask-cell-component",
                        ["severity"] = areaKm2 >= 10000 ? "critical" : areaKm2 >= 100 ? "high" : "medium"
                    })));
            }
        }
        await SaveCheckpoint("published-cell-off-mask-components-complete", new
        {
            scannedCellCount = sourceCellIndex,
            displayComponentCount = Math.Min(100, sourceOutsideComponents.Count),
            elapsedMilliseconds = sourceOutsideTimer.ElapsedMilliseconds
        });
        diagnostics.AddRange(sourceOutsideComponents.OrderByDescending(item => item.AreaKm2).Take(100).Select(item => item.Feature));

        foreach (var id in originalInvalidCells)
        {
            var city = cityById[id];
            diagnostics.Add(Feature("invalid-source-cell", GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat)),
                new Dictionary<string, object?>
                {
                    ["id"] = id, ["name"] = city.Name,
                    ["territoryCode"] = territoryByCityId[id],
                    ["ownerCode"] = ownerCodeByCityId.TryGetValue(id, out var owner) ? owner : territoryByCityId[id],
                    ["validity"] = false,
                    ["category"] = "invalid-source-cell", ["severity"] = "critical"
                }));
        }
        foreach (var id in serializedInvalidIds)
        {
            var city = cityById[id];
            diagnostics.Add(Feature("invalid-experimental-cell", GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat)),
                new Dictionary<string, object?> { ["id"] = id, ["name"] = city.Name, ["validity"] = false,
                    ["category"] = "invalid-experimental-cell", ["severity"] = "critical" }));
        }

        var inventoryPointFeatures = uncoveredCities.Select(row =>
        {
            var type = row.GetType();
            var id = (long)type.GetProperty("id")!.GetValue(row)!;
            var city = cityById[id];
            var otherTerritories = (string[])type.GetProperty("coveredByOtherTerritoryMasks")!.GetValue(row)!;
            var distanceMeters = (double)type.GetProperty("distanceMeters")!.GetValue(row)!;
            return Feature("city-outside-mask", GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat)), new Dictionary<string, object?>
            {
                ["id"] = id, ["name"] = city.Name,
                ["territoryCode"] = territoryByCityId[id],
                ["ownerCode"] = ownerCodeByCityId.TryGetValue(id, out var owner) ? owner : territoryByCityId[id],
                ["distanceMeters"] = distanceMeters,
                ["coveredByOtherTerritoryMasks"] = otherTerritories,
                ["category"] = "city-outside-mask",
                ["severity"] = distanceMeters > 10000 ? "high" : distanceMeters > 1000 ? "medium" : "low"
            });
        });
        diagnostics.AddRange(inventoryPointFeatures);
        diagnostics.AddRange(baselineInventory.Rows.Select(row =>
        {
            var type = row.GetType();
            var id = (long)type.GetProperty("id")!.GetValue(row)!;
            var city = cityById[id];
            var distanceMeters = (double)type.GetProperty("distanceMeters")!.GetValue(row)!;
            return Feature("city-outside-mask-before", GeometryFactory.CreatePoint(new Coordinate(city.Lon, city.Lat)),
                new Dictionary<string, object?>
                {
                    ["id"] = id, ["name"] = city.Name,
                    ["territoryCode"] = sourceTerritoryByCityId[id],
                    ["ownerCode"] = sourceOwnerCodeByCityId[id],
                    ["distanceMeters"] = distanceMeters,
                    ["category"] = "city-outside-mask", ["severity"] = distanceMeters > 10000 ? "high" : distanceMeters > 1000 ? "medium" : "low",
                    ["comparison"] = "baseline"
                });
        }));

        var allTerritoryAreaMetrics = perTerritoryCellCoverage;
        var cellUnionTimer = Stopwatch.StartNew();
        var nonEmptyCellGeometries = phaseCells.Select(item => item.Geometry).Where(geometry => !geometry.IsEmpty).ToArray();
        var generatedCellUnion = nonEmptyCellGeometries.Length == 0
            ? GeometryFactory.CreatePolygon()
            : UnaryUnionOp.Union(nonEmptyCellGeometries);
        if (!generatedCellUnion.IsValid) generatedCellUnion = generatedCellUnion.Buffer(0);
        var maskWorldGain = SafeDifference(generatedCellUnion, sourceMaskUnion);
        var maskWorldLoss = SafeDifference(sourceMaskUnion, generatedCellUnion);
        (int Count, double AreaKm2) AddWorldUnionHoleDiagnostics(Geometry union, string version)
        {
            var count = 0;
            var areaSumKm2 = 0.0;
            foreach (var polygon in EnumeratePolygons(union))
            for (var ringIndex = 0; ringIndex < polygon.NumInteriorRings; ringIndex++)
            {
                var ring = polygon.GetInteriorRingN(ringIndex);
                var holePolygon = GeometryFactory.CreatePolygon(GeometryFactory.CreateLinearRing(ring.Coordinates));
                var areaKm2 = GeometryAreaKm2(holePolygon);
                count++;
                areaSumKm2 += areaKm2;
                diagnostics.Add(Feature("world-union-hole", ring, new Dictionary<string, object?>
                {
                    ["version"] = version, ["ringIndex"] = ringIndex, ["areaKm2"] = areaKm2,
                    ["category"] = "world-union-hole",
                    ["severity"] = areaKm2 >= 10000 ? "critical" : areaKm2 >= 100 ? "high" : "medium"
                }));
            }
            return (count, areaSumKm2);
        }
        var sourceWorldHoles = AddWorldUnionHoleDiagnostics(sourceMaskUnion, "corrected-territory-mask-union");
        var generatedWorldHoles = AddWorldUnionHoleDiagnostics(generatedCellUnion, "serialized-regenerated-cell-union");
        var diagnosticsPath = Path.Combine(outDir, "global-frontier-inspection-diagnostics.geojson");
        await File.WriteAllTextAsync(diagnosticsPath,
            JsonSerializer.Serialize(new { type = "FeatureCollection", features = diagnostics }));
        var worldCellCoverageMilliseconds = cellUnionTimer.ElapsedMilliseconds;
        var sourceExactEdgeSet = sourceEdgeSet;
        var exactCellEdgeSet = exactCellAdjacencyPairs;
        var toleranceCellEdgeSet = toleranceOnlyCellAdjacencyPairs;
        var doualaId = 2232593L;
        var doualaCell = phaseCells.SingleOrDefault(item => item.City.Id == doualaId);
        var doualaCity = cityById.GetValueOrDefault(doualaId);
        var sourceDoualaNeighbors = sourceEdgeSet.Where(pair => pair.Item1 == doualaId || pair.Item2 == doualaId)
            .Select(pair => pair.Item1 == doualaId ? pair.Item2 : pair.Item1).OrderBy(id => id).ToArray();
        var generatedDoualaNeighbors = reconstructedAdjacencyPairs.Where(pair => pair.A == doualaId || pair.B == doualaId)
            .Select(pair => pair.A == doualaId ? pair.B : pair.A).OrderBy(id => id).ToArray();
        var doualaValidation = new
        {
            id = doualaId,
            name = doualaCity?.Name,
            present = doualaCity is not null && experimentalCellPayload.Count(item =>
                (long)item.GetType().GetProperty("id")!.GetValue(item)! == doualaId) == 1,
            territoryCode = doualaCell?.TerritoryCode ?? (doualaCity is null ? null : territoryByCityId[doualaId]),
            ownerCode = doualaCell?.OwnerCode ?? (doualaCity is null ? null : ownerCodeByCityId.GetValueOrDefault(doualaId)),
            empty = doualaCell is null || doualaCell.Geometry.IsEmpty,
            valid = doualaCell is not null && doualaCell.Geometry.IsValid,
            seedCovered = doualaCity is not null && doualaCell is not null && doualaCell.Geometry.Covers(
                GeometryFactory.CreatePoint(new Coordinate(doualaCity.Lon, doualaCity.Lat))),
            sourceNeighborCount = sourceDoualaNeighbors.Length,
            generatedNeighborCount = generatedDoualaNeighbors.Length,
            lostNeighbors = sourceDoualaNeighbors.Except(generatedDoualaNeighbors).ToArray(),
            addedNeighbors = generatedDoualaNeighbors.Except(sourceDoualaNeighbors).ToArray()
        };

        await SaveCheckpoint("global-cell-coverage-and-serialization-checks-complete", new
        {
            cellCount = experimentalCellPayload.Count,
            territoryCount = masks.Count,
            invalidCellCount = serializedInvalidIds.Count,
            emptyCellCount = serializedEmptyIds.Count,
            cellUnionAreaKm2 = GeometryAreaKm2(generatedCellUnion),
            gainedCoverageKm2 = GeometryAreaKm2(maskWorldGain),
            lostCoverageKm2 = GeometryAreaKm2(maskWorldLoss),
            sourceWorldUnionHoleCount = sourceWorldHoles.Count,
            sourceWorldUnionHoleAreaKm2 = sourceWorldHoles.AreaKm2,
            generatedWorldUnionHoleCount = generatedWorldHoles.Count,
            generatedWorldUnionHoleAreaKm2 = generatedWorldHoles.AreaKm2,
            crossTerritoryOverlapPairCount = crossTerritoryCellOverlapPairCount,
            crossTerritoryOverlapAreaKm2 = crossTerritoryCellOverlapAreaKm2,
            cellOverlapIntersectionExceptionCount,
            cellAdjacencyIntersectionExceptionCount,
            elapsedMilliseconds = worldCellCoverageMilliseconds,
            doualaValidation
        });
        var manifest = new
        {
            schema = "world-conquest.phase13-inspection.v1",
            generatedAtUtc = DateTime.UtcNow,
            branchSha = Environment.GetEnvironmentVariable("WORLD_CONQUEST_BRANCH_SHA") ??
                Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "local-unpinned",
            variant,
            sourceGraphSha256 = graphSha256,
            sourceHashes,
            regionalNaturalEarthFeatures,
            exclusiveTerritoryCorrections,
            abuMusaCorrection,
            territoryMaskCoverage = new
            {
                territoryCount = masks.Count,
                invalidTerritories = masks.Where(item => item.Value.IsEmpty || !item.Value.IsValid)
                    .Select(item => item.Key).OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                positiveAreaOverlapPairCount = territoryMaskOverlapPairCount,
                pairwiseOverlapAreaKm2 = territoryMaskPairwiseOverlapAreaKm2,
                sourceWorldUnionHoleCount = sourceWorldHoles.Count,
                sourceWorldUnionHoleAreaKm2 = sourceWorldHoles.AreaKm2,
                coastlineDifferenceKm = LengthKm(sourceMaskCoastline.SymmetricDifference(rebuiltMaskCoastline))
            },
            maskCorrections = maskCorrectionRows,
            territoryReconstruction = new
            {
                expectedTerritories = 243,
                reconstructedTerritories = rebuiltTerritories.Count,
                missingTerritories = masks.Keys.Except(rebuiltTerritories.Keys, StringComparer.OrdinalIgnoreCase).ToArray(),
                invalidTerritories = rebuiltTerritories.Where(item => !item.Value.IsValid || item.Value.IsEmpty).Select(item => item.Key).ToArray(),
                topologicallyEqualTerritoryCount = masks.Count(item => rebuiltTerritories.TryGetValue(item.Key, out var output) &&
                    output.EqualsTopologically(item.Value)),
                gainedAreaKm2 = allTerritoryAreaMetrics.Sum(row => (double)row.GetType().GetProperty("gainedAreaKm2")!.GetValue(row)!),
                lostAreaKm2 = allTerritoryAreaMetrics.Sum(row => (double)row.GetType().GetProperty("lostAreaKm2")!.GetValue(row)!),
                lostAdjacencies = lostTerritoryAdjacencies,
                addedAdjacencies = addedTerritoryAdjacencies,
                exactMaskAdjacencyCount = territorialAdjacencies.Count,
                toleranceOnlyMaskAdjacencyCount = toleranceAdjacencies.Count,
                exactMethodBAdjacencyCount = reconstructedTerritorialAdjacencies.Count,
                toleranceOnlyMethodBAdjacencyCount = reconstructedToleranceAdjacencies.Count,
                historicalGraphAdjacencyCount = publishedTerritoryAdjacencies.Length,
                lostHistoricalAdjacencies,
                addedHistoricalAdjacencies
            },
            cityMaskInventory = new
            {
                beforeFile = Path.GetFileName(outsideCitiesBeforePath),
                beforeCsvFile = Path.GetFileName(inventoryBeforeCsvPath),
                beforeTotal = baselineInventory.Rows.Count,
                beforeBucketCounts = baselineInventory.BucketCounts,
                file = Path.GetFileName(outsideCitiesPath),
                csvFile = Path.GetFileName(inventoryCsvPath),
                total = uncoveredCities.Count,
                bucketCounts = correctedInventory.BucketCounts
            },
            experimentalCellGraph = new
            {
                file = Path.GetFileName(experimentalGraphPath),
                expectedCells = 9895,
                actualCells = experimentalCellPayload.Count,
                expectedTerritories = 243,
                actualTerritories = masks.Count,
                emptyCellCount = serializedEmptyIds.Count,
                emptyCellIds = serializedEmptyIds,
                invalidCellCountAfterSerialization = serializedInvalidIds.Count,
                invalidCellIds = serializedInvalidIds,
                originalInvalidCellIds = originalInvalidCells,
                serializedComponentLossCount,
                serializedComponentGainCount = serializationComponentChanges.Sum(item =>
                    (int)item.GetType().GetProperty("componentsAdded")!.GetValue(item)!),
                serializedComponentChanges = serializationComponentChanges,
                serializedRingLossCount,
                serializedRingGainCount = serializationRingChanges.Sum(item =>
                    (int)item.GetType().GetProperty("ringsAdded")!.GetValue(item)!),
                serializedRingChanges = serializationRingChanges,
                citySeedCoveredCount,
                citySeedUncoveredCount = cities.Count - citySeedCoveredCount,
                componentCounts = new
                {
                    source = sourceGeometryById.Values.Sum(CountPolygonParts),
                    rebuilt = phaseCells.Sum(item => CountPolygonParts(item.Geometry))
                },
                interiorRingCounts = new
                {
                    source = sourceGeometryById.Values.Sum(CountInteriorRings),
                    rebuilt = phaseCells.Sum(item => CountInteriorRings(item.Geometry))
                },
                totalGainedAreaKm2 = allTerritoryAreaMetrics.Sum(row => (double)row.GetType().GetProperty("gainedAreaKm2")!.GetValue(row)!),
                totalLostAreaKm2 = allTerritoryAreaMetrics.Sum(row => (double)row.GetType().GetProperty("lostAreaKm2")!.GetValue(row)!),
                worldCellUnionAreaKm2 = GeometryAreaKm2(generatedCellUnion),
                sourceMaskUnionAreaKm2 = GeometryAreaKm2(sourceMaskUnion),
                worldCoverageGainKm2 = GeometryAreaKm2(maskWorldGain),
                worldCoverageLossKm2 = GeometryAreaKm2(maskWorldLoss),
                worldUnionHoles = new
                {
                    correctedMaskCount = sourceWorldHoles.Count,
                    correctedMaskAreaKm2 = sourceWorldHoles.AreaKm2,
                    regeneratedCellCount = generatedWorldHoles.Count,
                    regeneratedCellAreaKm2 = generatedWorldHoles.AreaKm2
                },
                worldCoverageValidationMilliseconds = worldCellCoverageMilliseconds,
                sameTerritoryOverlapPairCount = sameTerritoryCellOverlapPairCount,
                sameTerritoryOverlapAreaKm2 = sameTerritoryCellOverlapAreaKm2,
                crossTerritoryOverlapPairCount = crossTerritoryCellOverlapPairCount,
                crossTerritoryOverlapAreaKm2 = crossTerritoryCellOverlapAreaKm2,
                cellOverlapIntersectionExceptionCount,
                cellOverlapIntersectionExceptionSamples,
                cellAdjacencyIntersectionExceptionCount,
                cellAdjacencyIntersectionExceptionSamples,
                sourceAdjacencyCount = sourceExactEdgeSet.Count,
                sourceEdges = sourceExactEdgeSet.Select(pair => new { a = pair.Item1, b = pair.Item2 }).ToArray(),
                exactReconstructedCellAdjacencyCount = exactCellEdgeSet.Count,
                toleranceOnlyReconstructedCellAdjacencyCount = toleranceCellEdgeSet.Count,
                reconstructedAdjacencyCount = reconstructedAdjacencyPairs.Count,
                lostAdjacencyCount = lostCellAdjacencies.Length,
                lostAdjacencies = lostCellAdjacencies,
                addedAdjacencyCount = addedCellAdjacencies.Length,
                addedAdjacencies = addedCellAdjacencies,
                territoryCoverage = allTerritoryAreaMetrics,
                doualaValidation
            },
            files = new[]
            {
                Path.GetFileName(territoryPath),
                Path.GetFileName(topologyPath),
                Path.GetFileName(experimentalGraphPath),
                Path.GetFileName(outsideCitiesPath),
                Path.GetFileName(outsideCitiesBeforePath),
                Path.GetFileName(inventoryCsvPath),
                Path.GetFileName(inventoryBeforeCsvPath),
                Path.GetFileName(diagnosticsPath),
                Path.GetFileName(checkpointPath)
            },
            timings = new
            {
                sourceGraphLoadingMilliseconds = sourceGraphMilliseconds,
                territorialAdjacencyAndCoastlineMilliseconds = territorialTopologyMilliseconds,
                cityInventoryMilliseconds = inventoryMilliseconds,
                baselineCityInventoryMilliseconds = baselineInventory.ElapsedMilliseconds,
                correctedCityInventoryMilliseconds = correctedInventory.ElapsedMilliseconds,
                baselineOutsideCityCount = baselineInventory.Rows.Count,
                correctedOutsideCityCount = uncoveredCities.Count,
                voronoiCellRegenerationMilliseconds = regenerationMilliseconds,
                cellSerializationValidationMilliseconds = serializationMilliseconds,
                perTerritoryCellCoverageMilliseconds = cellTerritoryCoverageTimer.ElapsedMilliseconds,
                cellOverlapAuditMilliseconds = cellOverlapTimer.ElapsedMilliseconds,
                regeneratedCellAdjacencyMilliseconds = cellAdjacencyMilliseconds,
                publishedCellOffMaskComponentAuditMilliseconds = sourceOutsideTimer.ElapsedMilliseconds,
                worldCellCoverageValidationMilliseconds = worldCellCoverageMilliseconds,
                totalMilliseconds = total.ElapsedMilliseconds
            },
            elapsedMilliseconds = total.ElapsedMilliseconds,
            processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
        };
        var manifestPath = Path.Combine(outDir, "global-frontier-inspection-manifest.json");
        await File.WriteAllTextAsync(manifestPath,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        await File.WriteAllTextAsync(checkpointPath, JsonSerializer.Serialize(new
        {
            schema = "world-conquest.phase13-checkpoint.v1",
            status = "completed",
            stage = "complete",
            variant,
            generatedAtUtc = DateTime.UtcNow,
            elapsedMilliseconds = total.ElapsedMilliseconds,
            processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64,
            files = manifest.files
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(
            $"Phase 1.3 inspection artifacts saved: {cities.Count:N0} regenerated cells, " +
            $"{uncoveredCities.Count} outside seeds, {lostCellAdjacencies.Length} cell adjacencies lost, " +
            $"{addedCellAdjacencies.Length} added; {total.Elapsed.TotalSeconds:F1}s.");

        return manifest;

        static IEnumerable<LineString> EnumerateLines(Geometry geometry)
        {
            if (geometry is LineString line) { yield return line; yield break; }
            if (geometry is not GeometryCollection collection) yield break;
            for (var i = 0; i < collection.NumGeometries; i++)
                foreach (var nested in EnumerateLines(collection.GetGeometryN(i))) yield return nested;
        }

        static IEnumerable<Polygon> EnumeratePolygons(Geometry geometry)
        {
            if (geometry is Polygon polygon) { yield return polygon; yield break; }
            if (geometry is not GeometryCollection collection) yield break;
            for (var i = 0; i < collection.NumGeometries; i++)
                foreach (var nested in EnumeratePolygons(collection.GetGeometryN(i))) yield return nested;
        }

        static double LengthKm(Geometry geometry)
        {
            return EnumerateLines(geometry).Sum(line =>
            {
                var coordinates = line.Coordinates;
                var totalKm = 0.0;
                for (var i = 1; i < coordinates.Length; i++)
                    totalKm += HaversineMeters(coordinates[i - 1], coordinates[i]) / 1000.0;
                return totalKm;
            });
        }

        static double EnvelopeDistanceMeters(Coordinate point, Envelope envelope)
        {
            const double radiusMeters = 6371008.8;
            static double R(double value) => value * Math.PI / 180.0;
            var longitudeSpan = envelope.MaxX - envelope.MinX;
            var longitudeDeltaDegrees = 180.0;
            if (longitudeSpan >= 360.0)
            {
                longitudeDeltaDegrees = 0;
            }
            else
            {
                for (var shift = -2; shift <= 2; shift++)
                {
                    var shiftedLongitude = point.X + shift * 360.0;
                    if (shiftedLongitude >= envelope.MinX && shiftedLongitude <= envelope.MaxX)
                    {
                        longitudeDeltaDegrees = 0;
                        break;
                    }
                    longitudeDeltaDegrees = Math.Min(longitudeDeltaDegrees,
                        Math.Min(Math.Abs(shiftedLongitude - envelope.MinX), Math.Abs(shiftedLongitude - envelope.MaxX)));
                }
            }
            var phi0 = R(point.Y);
            var deltaLambda = R(Math.Min(180.0, longitudeDeltaDegrees));
            var coefficientSin = Math.Sin(phi0);
            var coefficientCos = Math.Cos(phi0) * Math.Cos(deltaLambda);
            double Dot(double latitude) => coefficientSin * Math.Sin(latitude) + coefficientCos * Math.Cos(latitude);
            var minLatitude = R(envelope.MinY);
            var maxLatitude = R(envelope.MaxY);
            var maximumDot = Math.Max(Dot(minLatitude), Dot(maxLatitude));
            var stationary = Math.Atan2(coefficientSin, coefficientCos);
            for (var shift = -2; shift <= 2; shift++)
            {
                var candidate = stationary + shift * 2.0 * Math.PI;
                if (candidate >= minLatitude && candidate <= maxLatitude)
                    maximumDot = Math.Max(maximumDot, Dot(candidate));
            }
            return radiusMeters * Math.Acos(Math.Clamp(maximumDot, -1.0, 1.0));
        }

        static double HaversineMeters(Coordinate a, Coordinate b)
        {
            const double radiusMeters = 6371008.8;
            static double R(double value) => value * Math.PI / 180.0;
            var dLat = R(b.Y - a.Y);
            var dLon = R(b.X - a.X);
            var latA = R(a.Y);
            var latB = R(b.Y);
            var h = Math.Pow(Math.Sin(dLat / 2), 2) +
                Math.Cos(latA) * Math.Cos(latB) * Math.Pow(Math.Sin(dLon / 2), 2);
            return 2 * radiusMeters * Math.Asin(Math.Min(1, Math.Sqrt(h)));
        }

        static Geometry SafeDifference(Geometry left, Geometry right)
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

        static int CountPolygonParts(Geometry geometry)
        {
            if (geometry.IsEmpty) return 0;
            if (geometry is Polygon) return 1;
            if (geometry is not GeometryCollection collection) return 0;
            var count = 0;
            for (var i = 0; i < collection.NumGeometries; i++) count += CountPolygonParts(collection.GetGeometryN(i));
            return count;
        }

        static int CountInteriorRings(Geometry geometry)
        {
            if (geometry.IsEmpty) return 0;
            if (geometry is Polygon polygon) return polygon.NumInteriorRings;
            if (geometry is not GeometryCollection collection) return 0;
            var count = 0;
            for (var i = 0; i < collection.NumGeometries; i++) count += CountInteriorRings(collection.GetGeometryN(i));
            return count;
        }

    }
}

