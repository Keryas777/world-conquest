using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Distance;
using NetTopologySuite.Operation.Union;

static partial class GlobalFrontierLab
{
    private sealed record Phase21Decision(string Label, string[] NameKeys, string TerritoryCode, string OwnerCode);

    private static readonly Phase21Decision[] Phase21Decisions =
    {
        new("Kafia Kingi", new[] { "kafia kingi" }, "SD", "SS"),
        new("Dzhankoy", new[] { "dzhankoy", "dzhankoi" }, "XC", "UA"),
        new("Abū Músá", new[] { "abu musa", "abu musa island" }, "IR", "AE")
    };

    public static async Task GeneratePhase21Async(string outDir)
    {
        var graphPath = Path.Combine(outDir, "voronoi-graph.json");
        var sourceText = await File.ReadAllTextAsync(graphPath);
        var sourceBytes = Encoding.UTF8.GetBytes(sourceText);
        var root = JsonNode.Parse(sourceText)?.AsObject()
            ?? throw new InvalidOperationException("Phase 2.1 input graph is not a JSON object.");
        var cellNodes = root["cells"]?.AsArray()
            ?? throw new InvalidOperationException("Phase 2.1 input graph has no cells array.");
        using var sourceDocument = JsonDocument.Parse(sourceText);
        var sourceCells = sourceDocument.RootElement.GetProperty("cells")
            .EnumerateArray().Select(ParseCell).OrderBy(cell => cell.Id).ToArray();
        if (sourceCells.Length != 9_895)
            throw new InvalidOperationException($"Phase 2.1 requires the qualified Reconstruction B cell set (9,895 cells); found {sourceCells.Length}.");

        var sourceById = sourceCells.ToDictionary(cell => cell.Id);
        var historicalPath = Path.Combine("docs", "voronoi-graph.json");
        using var historicalDocumentForEdges = JsonDocument.Parse(await File.ReadAllTextAsync(historicalPath));
        var historicalEdgesForRebuild = historicalDocumentForEdges.RootElement.GetProperty("edges")
            .EnumerateArray().Select(element => new Edge(
                element.GetProperty("a").GetInt64(),
                element.GetProperty("b").GetInt64(),
                element.TryGetProperty("foreign", out var foreign) && foreign.GetBoolean()))
            .ToArray();
        var exactEdges = new List<Edge>(26_177);
        foreach (var historicalEdge in historicalEdgesForRebuild)
        {
            if (!sourceById.TryGetValue(historicalEdge.A, out var a) ||
                !sourceById.TryGetValue(historicalEdge.B, out var b))
                continue;
            var shared = SafeIntersection(a.Geometry.Boundary, b.Geometry.Boundary);
            if (EnumerateLines(shared).Sum(line => line.Length) > 1e-6)
                exactEdges.Add(new Edge(historicalEdge.A, historicalEdge.B, a.Owner != b.Owner));
        }
        var sourceEdges = exactEdges.OrderBy(edge => edge.A).ThenBy(edge => edge.B).ToArray();
        if (sourceEdges.Length != 26_177)
            throw new InvalidOperationException($"Qualified Reconstruction B should produce 26,177 exact positive-linear cell contacts; found {sourceEdges.Length}.");

        var edgeNodes = new JsonArray();
        foreach (var edge in sourceEdges)
            edgeNodes.Add(new JsonObject
            {
                ["a"] = edge.A,
                ["b"] = edge.B,
                ["foreign"] = edge.Foreign
            });
        root["edges"] = edgeNodes;
        root["schema"] = "world-conquest.phase21-candidate-geographic-graph.v1";
        root["status"] = "experimental-decisions-applied-and-exact-edges-rebuilt";
        var assignmentResults = new List<object>();

        foreach (var decision in Phase21Decisions)
        {
            var keys = decision.NameKeys.Select(NormalizePhase21CityName).ToHashSet(StringComparer.Ordinal);
            var matches = sourceCells.Where(cell => keys.Contains(NormalizePhase21CityName(cell.Name))).ToArray();
            if (matches.Length != 1)
            {
                var nearby = sourceCells
                    .Where(cell => decision.NameKeys.Any(key =>
                        NormalizePhase21CityName(cell.Name).Contains(NormalizePhase21CityName(key), StringComparison.Ordinal)))
                    .Select(cell => $"{cell.Id}:{cell.Name}:{cell.Territory}/{cell.Owner}")
                    .Take(10);
                throw new InvalidOperationException(
                    $"Phase 2.1 decision target '{decision.Label}' matched {matches.Length} cells; exact aliases are required. Nearby: {string.Join(", ", nearby)}");
            }

            var source = matches[0];
            var node = cellNodes.SingleOrDefault(item =>
                item is JsonObject obj && obj["id"]?.GetValue<long>() == source.Id) as JsonObject
                ?? throw new InvalidOperationException($"Phase 2.1 cell JSON for {source.Id} was not found.");
            var territoryBefore = node["territoryCode"]?.GetValue<string>() ?? "";
            var ownerBefore = node["ownerCode"]?.GetValue<string>() ?? "";
            node["territoryCode"] = decision.TerritoryCode;
            node["ownerCode"] = decision.OwnerCode;
            assignmentResults.Add(new
            {
                label = decision.Label,
                cellId = source.Id,
                name = source.Name,
                sourceCountry = source.Country,
                territoryCodeBefore = territoryBefore,
                territoryCodeAfter = decision.TerritoryCode,
                ownerCodeBefore = ownerBefore,
                ownerCodeAfter = decision.OwnerCode,
                sourceLatitude = source.Latitude,
                sourceLongitude = source.Longitude,
                population = source.Population,
                geometryChanged = false
            });
        }

        var ownerById = new Dictionary<long, string>(sourceById.Count);
        foreach (var cell in sourceCells)
        {
            var node = cellNodes.Single(item =>
                item is JsonObject obj && obj["id"]?.GetValue<long>() == cell.Id)!.AsObject();
            ownerById[cell.Id] = node["ownerCode"]?.GetValue<string>() ?? "";
        }
        foreach (var edgeNode in edgeNodes)
        {
            var edge = edgeNode?.AsObject() ?? throw new InvalidOperationException("Invalid graph edge entry.");
            var a = edge["a"]?.GetValue<long>() ?? throw new InvalidOperationException("Graph edge has no endpoint a.");
            var b = edge["b"]?.GetValue<long>() ?? throw new InvalidOperationException("Graph edge has no endpoint b.");
            edge["foreign"] = ownerById[a] != ownerById[b];
        }

        var candidateText = root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        var candidateBytes = Encoding.UTF8.GetBytes(candidateText);
        using var candidateDocument = JsonDocument.Parse(candidateText);
        var candidateCells = candidateDocument.RootElement.GetProperty("cells")
            .EnumerateArray().Select(ParseCell).OrderBy(cell => cell.Id).ToArray();
        var candidateEdges = candidateDocument.RootElement.GetProperty("edges")
            .EnumerateArray().Select(element => new Edge(
                element.GetProperty("a").GetInt64(),
                element.GetProperty("b").GetInt64(),
                element.TryGetProperty("foreign", out var foreign) && foreign.GetBoolean()))
            .ToArray();

        var geometryPreserved = sourceCells.Length == candidateCells.Length &&
            sourceCells.All(source => candidateCells.Any(candidate =>
                candidate.Id == source.Id && source.Geometry.EqualsExact(candidate.Geometry)));
        var coordinatesPreserved = sourceCells.Length == candidateCells.Length &&
            sourceCells.All(source => candidateCells.Any(candidate =>
                candidate.Id == source.Id && candidate.Latitude == source.Latitude && candidate.Longitude == source.Longitude));
        var idsPreserved = sourceCells.Select(cell => cell.Id).SequenceEqual(candidateCells.Select(cell => cell.Id));
        var territoryCountsBefore = CountByTerritory(sourceCells);
        var territoryCountsAfter = CountByTerritory(candidateCells);
        var ownerCountsBefore = CountByOwner(sourceCells);
        var ownerCountsAfter = CountByOwner(candidateCells);
        var changedTerritoryCounts = territoryCountsBefore.Keys.Concat(territoryCountsAfter.Keys)
            .Distinct(StringComparer.Ordinal).OrderBy(code => code, StringComparer.Ordinal)
            .Select(code => new
            {
                territoryCode = code,
                before = territoryCountsBefore.GetValueOrDefault(code),
                after = territoryCountsAfter.GetValueOrDefault(code),
                delta = territoryCountsAfter.GetValueOrDefault(code) - territoryCountsBefore.GetValueOrDefault(code)
            })
            .Where(item => item.delta != 0).ToArray();
        var ownerByEdgeBefore = sourceEdges.ToDictionary(edge => CellPairKey(edge.A, edge.B), edge => edge.Foreign, StringComparer.Ordinal);
        var changedPoliticalEdges = candidateEdges
            .Where(edge => ownerByEdgeBefore.TryGetValue(CellPairKey(edge.A, edge.B), out var prior) && prior != edge.Foreign)
            .OrderBy(edge => edge.A).ThenBy(edge => edge.B)
            .Select(edge => new { a = edge.A, b = edge.B, foreignBefore = ownerByEdgeBefore[CellPairKey(edge.A, edge.B)], foreignAfter = edge.Foreign })
            .ToArray();

        var audit = new
        {
            schema = "world-conquest.phase21-validated-rattachements.v1",
            generatedUtc = DateTime.UtcNow.ToString("O"),
            status = "experimental-development-candidate",
            input = new
            {
                qualifiedBGraphSha256 = Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant(),
                cellCount = sourceCells.Length,
                territoryCount = territoryCountsBefore.Count,
                edgeCount = sourceEdges.Length,
                edgeRebuild = new
                {
                    historicalBaselineEdgeCount = historicalEdgesForRebuild.Length,
                    exactCandidateEdgeCount = sourceEdges.Length,
                    newEdgesRelativeToHistorical = 0,
                    criterion = "Retain historical candidate pairs whose Reconstruction B cell boundaries share a positive-length linear component under the previously qualified exact-contact procedure; the separate contact audit reports metric lengths and applies no new minimum."
                }
            },
            candidate = new
            {
                graphFile = "global-frontier-phase21-candidate-voronoi-graph.json",
                graphSha256 = Convert.ToHexString(SHA256.HashData(candidateBytes)).ToLowerInvariant(),
                cellCount = candidateCells.Length,
                territoryCount = territoryCountsAfter.Count,
                edgeCount = candidateEdges.Length
            },
            assignments = assignmentResults,
            preservation = new
            {
                stableCellIds = idsPreserved,
                sourceCoordinatesPreserved = coordinatesPreserved,
                sourceGeometriesPreserved = geometryPreserved,
                populationPreserved = sourceCells.Length == candidateCells.Length &&
                    sourceCells.All(source => candidateCells.Any(candidate =>
                        candidate.Id == source.Id && candidate.Population == source.Population)),
                citySelectionRerun = false,
                quotaFormulaChanged = false
            },
            counts = new
            {
                effectiveCellsByTerritoryBefore = territoryCountsBefore,
                effectiveCellsByTerritoryAfter = territoryCountsAfter,
                changedEffectiveTerritoryCounts = changedTerritoryCounts,
                ownerCountsBefore,
                ownerCountsAfter,
                foreignEdgeCountBefore = sourceEdges.Count(edge => edge.Foreign),
                foreignEdgeCountAfter = candidateEdges.Count(edge => edge.Foreign),
                changedPoliticalEdgeCount = changedPoliticalEdges.Length,
                changedPoliticalEdges
            },
            quotaStatus = new
            {
                formula = "unchanged",
                selection = "not rerun; no city added or removed",
                effectiveCounts = "measured directly from the qualified candidate graph above",
                theoreticalQuota = "not recomputed; quota source tables are not part of this graph-only experiment"
            }
        };

        var candidatePath = Path.Combine(outDir, "global-frontier-phase21-candidate-voronoi-graph.json");
        await File.WriteAllTextAsync(candidatePath, candidateText);
        await File.WriteAllTextAsync(graphPath, candidateText);
        await File.WriteAllTextAsync(Path.Combine(outDir, "global-frontier-phase21-decision-audit.json"),
            JsonSerializer.Serialize(audit, new JsonSerializerOptions { WriteIndented = true }));
        await WritePhase21HistoricalContactAuditAsync(outDir, candidateCells, candidateEdges);

        if (!idsPreserved || !coordinatesPreserved || !geometryPreserved ||
            candidateCells.Length != sourceCells.Length || assignmentResults.Count != 3)
            throw new InvalidOperationException("Phase 2.1 candidate failed identity, source-coordinate, geometry or assignment preservation checks.");

        Console.WriteLine($"Phase 2.1 validated assignments: {assignmentResults.Count} cells; " +
            $"effective territory-count changes={changedTerritoryCounts.Length}; political edge changes={changedPoliticalEdges.Length}; " +
            $"cell IDs/coordinates/geometries preserved={idsPreserved}/{coordinatesPreserved}/{geometryPreserved}.");
        Console.WriteLine("Phase 2.1 reconstruction input: Reconstruction B + D-05/D-06/D-07 candidate; 9,895 cells and 26,177 exact positive-linear edges. The four global simplification methods will be rebuilt from this candidate; execution scope is global reconstruction.");
        await GenerateAsync(outDir);
    }

    private static string NormalizePhase21CityName(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        return new string(decomposed
            .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark &&
                                char.IsLetterOrDigit(character))
            .Select(char.ToLowerInvariant).ToArray());
    }

    private static SortedDictionary<string, int> CountByTerritory(IEnumerable<Cell> cells)
    {
        var result = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in cells.GroupBy(cell => cell.Territory, StringComparer.Ordinal))
            result[group.Key] = group.Count();
        return result;
    }

    private static SortedDictionary<string, int> CountByOwner(IEnumerable<Cell> cells)
    {
        var result = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in cells.GroupBy(cell => cell.Owner, StringComparer.Ordinal))
            result[group.Key] = group.Count();
        return result;
    }

    private static async Task WritePhase21HistoricalContactAuditAsync(
        string outDir, Cell[] candidateCells, Edge[] candidateEdges)
    {
        using var historicalDocument = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine("docs", "voronoi-graph.json")));
        var historicalRoot = historicalDocument.RootElement;
        var historicalCells = historicalRoot.GetProperty("cells").EnumerateArray()
            .Select(ParseCell).ToDictionary(cell => cell.Id);
        var historicalEdges = historicalRoot.GetProperty("edges").EnumerateArray()
            .Select(element => new Edge(
                element.GetProperty("a").GetInt64(),
                element.GetProperty("b").GetInt64(),
                element.TryGetProperty("foreign", out var foreign) && foreign.GetBoolean()))
            .ToArray();
        var candidateById = candidateCells.ToDictionary(cell => cell.Id);
        var candidateEdgeKeys = candidateEdges.Select(edge => CellPairKey(edge.A, edge.B))
            .ToHashSet(StringComparer.Ordinal);
        var cellComponents = BuildPhase21CellComponents(candidateCells, candidateEdges);
        var territoryParts = candidateCells.GroupBy(cell => cell.Territory, StringComparer.Ordinal)
            .Select(group => UnaryUnionOp.Union(group.Select(cell => cell.Geometry))).ToArray();
        var land = UnaryUnionOp.Union(territoryParts);
        if (!land.IsValid) land = land.Buffer(0);

        var missingHistorical = historicalEdges
            .Where(edge => !candidateEdgeKeys.Contains(CellPairKey(edge.A, edge.B)))
            .GroupBy(edge => CellPairKey(edge.A, edge.B), StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(edge => edge.A).ThenBy(edge => edge.B)
            .Select(edge =>
            {
                if (!historicalCells.TryGetValue(edge.A, out var historicalA) ||
                    !historicalCells.TryGetValue(edge.B, out var historicalB) ||
                    !candidateById.TryGetValue(edge.A, out var candidateA) ||
                    !candidateById.TryGetValue(edge.B, out var candidateB))
                    return (object)new
                    {
                        cellA = edge.A,
                        cellB = edge.B,
                        historicalForeign = edge.Foreign,
                        qualification = "missing-cell-id",
                        candidateEdgePresent = false
                    };

                var historicalIntersection = SafeIntersection(historicalA.Geometry, historicalB.Geometry);
                var candidateIntersection = SafeIntersection(candidateA.Geometry, candidateB.Geometry);
                var historicalLines = EnumerateLines(historicalIntersection).ToArray();
                var candidateLines = EnumerateLines(candidateIntersection).ToArray();
                var historicalLengthMeters = historicalLines.Sum(line => LengthKm(line.Coordinates)) * 1000.0;
                var candidateLengthMeters = candidateLines.Sum(line => LengthKm(line.Coordinates)) * 1000.0;
                var candidateDistanceMeters = 0.0;
                var nearestGapLandLengthMeters = 0.0;
                if (candidateIntersection.IsEmpty)
                {
                    var nearest = DistanceOp.NearestPoints(candidateA.Geometry, candidateB.Geometry);
                    candidateDistanceMeters = HaversineKm(nearest[0], nearest[1]) * 1000.0;
                    var gapLine = Factory.CreateLineString(new[] { nearest[0], nearest[1] });
                    nearestGapLandLengthMeters = EnumerateLines(SafeIntersection(land, gapLine))
                        .Sum(line => LengthKm(line.Coordinates)) * 1000.0;
                }
                var componentA = cellComponents.GetValueOrDefault(edge.A, edge.A);
                var componentB = cellComponents.GetValueOrDefault(edge.B, edge.B);
                var qualification = candidateLengthMeters > 0
                    ? "positive-linear-contact-measured"
                    : !candidateIntersection.IsEmpty && candidateIntersection.Dimension == Dimension.Point
                        ? "point-contact"
                        : candidateIntersection.IsEmpty && candidateDistanceMeters > 0 && nearestGapLandLengthMeters == 0
                            ? "water-separated-nearest-gap"
                            : candidateIntersection.IsEmpty
                                ? "disjoint-measured-gap"
                                : candidateIntersection.Dimension == Dimension.Surface
                                    ? "overlap"
                                    : "nonlinear-intersection";
                return (object)new
                {
                    cellA = edge.A,
                    cellB = edge.B,
                    nameA = candidateA.Name,
                    nameB = candidateB.Name,
                    territoryA = candidateA.Territory,
                    territoryB = candidateB.Territory,
                    ownerA = candidateA.Owner,
                    ownerB = candidateB.Owner,
                    historicalForeign = edge.Foreign,
                    candidateForeign = candidateA.Owner != candidateB.Owner,
                    candidateEdgePresent = false,
                    historicalIntersectionType = historicalIntersection.GeometryType,
                    historicalLinearComponentCount = historicalLines.Length,
                    historicalSharedBoundaryLengthMeters = historicalLengthMeters,
                    candidateIntersectionType = candidateIntersection.GeometryType,
                    candidateLinearComponentCount = candidateLines.Length,
                    candidateHasContinuousLinearContact = candidateLines.Length > 0,
                    candidateSharedBoundaryLengthMeters = candidateLengthMeters,
                    candidateCellDistanceMeters = candidateDistanceMeters,
                    nearestGapLandLengthMeters,
                    candidateLandComponentA = componentA,
                    candidateLandComponentB = componentB,
                    candidateCellsInSameLandComponent = componentA == componentB,
                    qualification,
                    requiresOwnerReview = qualification is "positive-linear-contact-measured" or "point-contact" or "disjoint-measured-gap"
                };
            }).ToArray();

        var qualificationCounts = missingHistorical
            .GroupBy(item => (string)item.GetType().GetProperty("qualification")!.GetValue(item)!)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var output = new
        {
            schema = "world-conquest.phase21-historical-contact-qualification.v1",
            generatedUtc = DateTime.UtcNow.ToString("O"),
            sourceGraph = "docs/voronoi-graph.json",
            candidateGraph = "global-frontier-phase21-candidate-voronoi-graph.json",
            historicalEdgeCount = historicalEdges.Length,
            candidateExactEdgeCount = candidateEdges.Length,
            expectedQualifiedExactEdgeCount = 26_177,
            historicalEdgesMissingFromCandidateCount = missingHistorical.Length,
            universalMinimumBoundaryLengthApplied = false,
            method = "Exact geometry intersection classification plus haversine length and cell-distance measurements; no angular or universal minimum-length cutoff.",
            qualificationCounts,
            relations = missingHistorical
        };
        await File.WriteAllTextAsync(Path.Combine(outDir, "global-frontier-phase21-contact-qualification.json"),
            JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static Dictionary<long, long> BuildPhase21CellComponents(Cell[] cells, Edge[] edges)
    {
        var parent = cells.ToDictionary(cell => cell.Id, cell => cell.Id);
        long Find(long id)
        {
            var root = id;
            while (parent[root] != root) root = parent[root];
            while (parent[id] != id)
            {
                var next = parent[id];
                parent[id] = root;
                id = next;
            }
            return root;
        }
        foreach (var edge in edges)
        {
            if (!parent.ContainsKey(edge.A) || !parent.ContainsKey(edge.B)) continue;
            var a = Find(edge.A);
            var b = Find(edge.B);
            if (a == b) continue;
            if (a < b) parent[b] = a;
            else parent[a] = b;
        }
        return cells.ToDictionary(cell => cell.Id, cell => Find(cell.Id));
    }
}
