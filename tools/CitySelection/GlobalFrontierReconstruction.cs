using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Noding;
using NetTopologySuite.Operation.Distance;
using NetTopologySuite.Operation.Linemerge;
using NetTopologySuite.Operation.Overlay;
using NetTopologySuite.Operation.OverlayNG;
using NetTopologySuite.Operation.Polygonize;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Operation.Valid;
using NetTopologySuite.Precision;

static partial class GlobalFrontierLab
{
    private const double AreaMembershipPrecisionFloorKm2 = 1e-6;
    private const double TerritoryOverlapDiagnosticThresholdKm2 = 1e-6;
    private static long _robustIntersectionFallbackCount;
    private static long _robustDifferenceFallbackCount;
    private static long _precisionReducedOverlayFallbackCount;

    private sealed record TerritorySource(string Code, string Owner, Cell[] Cells, Geometry Geometry);
    private sealed record TerritoryBorder(string Key, string A, string B, string OwnerA, string OwnerB,
        LineString[] SourceLines);
    private sealed record TerritoryOverlap(string A, string B, double AreaKm2);
    private sealed record FaceSourceOverlap(string Territory, double IntersectionAreaDegrees2, double FractionOfFace,
        double FaceOutsideMaskAreaDegrees2, double FaceOutsideMaskAreaKm2, bool AreaCoveredWithinArealThreshold,
        double AreaMembershipPrecisionFloorKm2, string? DifferenceError);
    private sealed record FaceOwnershipIssue(int FaceIndex, string Kind, double AreaDegrees2,
        double AreaKm2, double CentroidLongitude, double CentroidLatitude,
        string[] FullyCoveringTerritories, string[] AreaCoveredTerritories, string[] PositiveOverlapTerritories,
        FaceSourceOverlap[] PositiveOverlaps, bool FaceValid, string? FaceValidityError,
        double[] Envelope, string[] CoverageEvaluationErrors, bool PositiveOverlapAreasMeasured = true);
    private sealed record NodedSegmentDiagnostics(int AtomicSegmentCount, int DistinctAtomicSegmentCount,
        int DuplicateSegmentOccurrenceCount, int DuplicateSegmentGroupCount, int OutputComponentCount,
        int OutputVertexCount, bool NodedGeometryValid, bool CanonicalGeometryValid);
    private sealed record NodedSegmentFingerprint(int AtomicSegmentCount, int DistinctSegmentCount, string Sha256);
    private sealed record NodedNetworkComparison(NodedSegmentFingerprint Explicit, NodedSegmentFingerprint NtsUnion,
        bool ExactAtomicSegmentSetsEqual);
    private sealed record CanonicalNodedNetwork(Geometry Geometry, NodedSegmentDiagnostics Diagnostics);
    private sealed record PolygonizationResult(Dictionary<string, Geometry> Territories,
        int FaceCount, int UnassignedFaceCount, int ExcludedWaterFaceCount,
        string[] MissingTerritories, string[] InvalidTerritories, bool FullUnionNodingFallback = false,
        int DangleCount = 0, double DangleLength = 0,
        int CutEdgeCount = 0, double CutEdgeLength = 0,
        int InvalidRingCount = 0, double InvalidRingLength = 0,
        Geometry[]? Dangles = null, Geometry[]? CutEdges = null, Geometry[]? InvalidRings = null,
        int MultiSourceFaceCount = 0, double MultiSourceFaceAreaDegrees2 = 0,
        int PartialSourceCoverageFaceCount = 0, long FaceExtractionMilliseconds = 0,
        long AttributionMilliseconds = 0, long OutputValidationMilliseconds = 0,
        int AmbiguousSourceOwnershipFaceCount = 0, string[]? AmbiguousSourceOwnershipTerritories = null,
        FaceOwnershipIssue[]? FaceOwnershipIssues = null, int FaceOwnershipIssueCount = 0,
        int AreaMembershipPrecisionFloorPairCount = 0, double AreaMembershipPrecisionFloorResidualKm2 = 0,
        bool FaceOwnershipAreasMeasured = true)
    {
        public int MissingTerritoryCount => MissingTerritories.Length;
        public int InvalidTerritoryCount => InvalidTerritories.Length;
    }
    private sealed record CellBuild(Cell Cell, Geometry Geometry, double SourceAreaKm2,
        double RebuiltAreaKm2, double GainedAreaKm2, double LostAreaKm2,
        bool SourceSeedCovered, bool RebuiltSeedCovered, double SeedDistanceMeters,
        bool LocalFallback, bool GeometryRepaired, bool Valid);

    private static void RunReconstructionSelfTests()
    {
        Polygon Rect(double x0, double y0, double x1, double y1) => Factory.CreatePolygon(new[]
        {
            new Coordinate(x0, y0), new Coordinate(x1, y0), new Coordinate(x1, y1),
            new Coordinate(x0, y1), new Coordinate(x0, y0)
        });
        var leftCell = new Cell(1, "AA", "AA", Rect(0, 0, 2, 2), "left", "AA", 1, 1, 1);
        var rightCell = new Cell(2, "BB", "BB", Rect(2, 0, 4, 2), "right", "BB", 1, 3, 1);
        var testLine = Factory.CreateLineString(new[] { new Coordinate(0, 0), new Coordinate(1, 1) });
        var testPoint = Factory.CreatePoint(new Coordinate(0, 0));
        if (SphericalAreaKm2(testLine) != 0 || SphericalAreaKm2(testPoint) != 0 ||
            PolygonComponentCount(testLine) != 0 || PolygonHoleCount(testLine) != 0 ||
            GeometryToGeoJsonObject(testLine) is not null)
            throw new InvalidOperationException("Reconstruction self-test failed: non-polygon geometries must terminate safely and report no polygon area/components.");
        var source = new Dictionary<string, TerritorySource>(StringComparer.Ordinal)
        {
            ["AA"] = new("AA", "AA", new[] { leftCell }, leftCell.Geometry),
            ["BB"] = new("BB", "BB", new[] { rightCell }, rightCell.Geometry)
        };
        var borders = BuildTerritoryBorders(source);
        if (borders.Count != 1 || borders[0].Key != "AA-BB")
            throw new InvalidOperationException("Reconstruction self-test failed: a shared territorial edge was not detected exactly once.");
        var land = UnaryUnionOp.Union(source.Values.Select(value => value.Geometry));
        var coast = EnumerateLines(land.Boundary).ToArray();
        foreach (var method in Methods)
        {
            var lineMap = borders.ToDictionary(border => border.Key, border => border.SourceLines, StringComparer.Ordinal);
            var first = BuildTerritoriesForMethod(method.Key, borders, lineMap, new HashSet<string>(), coast, source);
            var second = BuildTerritoriesForMethod(method.Key, borders, lineMap, new HashSet<string>(), coast, source);
            if (first.MissingTerritoryCount != 0 || first.InvalidTerritoryCount != 0 || first.UnassignedFaceCount != 0 ||
                GetTerritoryAdjacencies(first.Territories).Count != 1 ||
                first.FullUnionNodingFallback || second.FullUnionNodingFallback ||
                source.Keys.Any(code => !first.Territories[code].EqualsTopologically(second.Territories[code])))
                throw new InvalidOperationException($"Reconstruction self-test failed: {method.Key} did not preserve shared topology and deterministic faces.");
        }

        var corner = new Dictionary<string, TerritorySource>(StringComparer.Ordinal)
        {
            ["AA"] = new("AA", "AA", Array.Empty<Cell>(), Rect(0, 0, 1, 1)),
            ["BB"] = new("BB", "BB", Array.Empty<Cell>(), Rect(1, 1, 2, 2))
        };
        if (BuildTerritoryBorders(corner).Count != 0)
            throw new InvalidOperationException("Reconstruction self-test failed: point-only contact was counted as a shared border.");

        var testCities = new Dictionary<string, List<City>>(StringComparer.Ordinal)
        {
            ["AA"] = new()
            {
                new City(11, "west", "AA", .5, .5, 1),
                new City(12, "east", "AA", .5, 1.5, 1)
            }
        };
        var testRawCells = VoronoiLab.BuildRawWorldCells(testCities,
            new Dictionary<string, Geometry>(StringComparer.Ordinal) { ["AA"] = Rect(0, 0, 2, 1) });
        if (testRawCells.Count != 2 || testCities["AA"].Any(city =>
                !testRawCells[city.Id].Covers(Factory.CreatePoint(new Coordinate(city.Lon, city.Lat)))))
            throw new InvalidOperationException("Reconstruction self-test failed: Delaunay-backed Voronoi cells did not retain both seed cities.");

        var microSegmentA = Factory.CreatePolygon(new[]
        {
            new Coordinate(9.4, 4.0),
            new Coordinate(9.45289060135816, 4.07696919910027),
            new Coordinate(9.45289060135816, 4.076969199100268),
            new Coordinate(9.6, 4.2), new Coordinate(9.6, 4.5),
            new Coordinate(9.4, 4.5), new Coordinate(9.4, 4.0)
        });
        var microSegmentB = Factory.CreatePolygon(new[]
        {
            new Coordinate(9.45, 4.05), new Coordinate(9.7, 4.05),
            new Coordinate(9.7, 4.3), new Coordinate(9.45, 4.3), new Coordinate(9.45, 4.05)
        });
        var robustDifference = OverlayAfterPrecisionReduction(microSegmentA, microSegmentB, SpatialFunction.Difference);
        if (robustDifference.IsEmpty || !robustDifference.IsValid)
            throw new InvalidOperationException("Reconstruction self-test failed: a near-zero edge difference was not resolved as a valid polygon.");

        var crossingLines = Factory.CreateGeometryCollection(new Geometry[]
        {
            Factory.CreateLineString(new[] { new Coordinate(0, 0), new Coordinate(2, 0), new Coordinate(2, 2), new Coordinate(0, 2), new Coordinate(0, 0) }),
            Factory.CreateLineString(new[] { new Coordinate(0, 0), new Coordinate(2, 2) }),
            Factory.CreateLineString(new[] { new Coordinate(0, 2), new Coordinate(2, 0) })
        });
        var nodedCrossing = NodeLinework(crossingLines);
        var crossingPolygonizer = new Polygonizer();
        crossingPolygonizer.Add(nodedCrossing);
        if (crossingPolygonizer.GetPolygons().Count != 4)
            throw new InvalidOperationException("Reconstruction self-test failed: indexed line noding did not split crossing boundaries into four valid faces.");

        var pairedMasks = CreateTestTerritories(("AA", Rect(0, 0, 2, 2)), ("BB", Rect(2, 0, 4, 2)));
        var pairedNoded = NodeLinework(CreateSourceContourLinework(pairedMasks));
        var pairedDuplicates = DiagnoseNodedSegments(pairedNoded);
        if (pairedDuplicates.DuplicateSegmentOccurrenceCount == 0)
            throw new InvalidOperationException("Reconstruction self-test failed: reversed duplicate segments on a shared border were not detected after noding.");
        var pairedDissolved = UnaryUnionOp.Union(pairedNoded);
        if (DiagnoseNodedSegments(NodeLinework(pairedDissolved)).DuplicateSegmentOccurrenceCount != 0)
            throw new InvalidOperationException("Reconstruction self-test failed: NetTopologySuite unary union did not dissolve reversed duplicate shared-border segments.");
        var pairedDeduplicatedNetwork = DeduplicateNodedSegments(pairedNoded);
        if (!pairedDeduplicatedNetwork.Geometry.EqualsTopologically(pairedDissolved))
            throw new InvalidOperationException("Reconstruction self-test failed: explicit direction-independent deduplication changed the NTS dissolved line set.");
        if (FingerprintNodedSegments(pairedDeduplicatedNetwork.Geometry) != FingerprintNodedSegments(pairedDissolved))
            throw new InvalidOperationException("Reconstruction self-test failed: exact atomic-segment fingerprints changed between explicit deduplication and NTS dissolution.");
        var pairedExplicit = PolygonizeNodedTerritoryLinework(pairedDeduplicatedNetwork.Geometry, pairedMasks, false);
        var pairedUnion = PolygonizeNodedTerritoryLinework(pairedDissolved, pairedMasks, false);
        if (pairedExplicit.MissingTerritoryCount != 0 || pairedUnion.MissingTerritoryCount != 0 ||
            pairedMasks.Keys.Any(code => !pairedExplicit.Territories[code].EqualsTopologically(pairedUnion.Territories[code])))
            throw new InvalidOperationException("Reconstruction self-test failed: explicit direction-independent deduplication and NTS dissolution changed the two-territory reconstruction.");

        var partialOverlap = CreateTestTerritories(("AA", Rect(0, 0, 2, 2)), ("BB", Rect(2, 1, 4, 3)));
        var partialNoded = NodeLinework(CreateSourceContourLinework(partialOverlap));
        if (DiagnoseNodedSegments(partialNoded).DuplicateSegmentOccurrenceCount == 0 ||
            PolygonizeNodedTerritoryLinework(DeduplicateNodedSegments(partialNoded).Geometry, partialOverlap, false).MissingTerritoryCount != 0)
            throw new InvalidOperationException("Reconstruction self-test failed: a partial shared-border overlap was not split, deduplicated and reconstructed.");

        var overlappingMasks = CreateTestTerritories(("AA", Rect(0, 0, 2, 2)), ("BB", Rect(1, 0, 3, 2)));
        AssertSourceContourReconstruction("preserved positive-area source overlap", overlappingMasks, 2, 1);
        var fastOverlapLinework = DeduplicateNodedSegments(
            NodeLinework(CreateSourceContourLinework(overlappingMasks))).Geometry;
        var fastOverlapRebuild = PolygonizeNodedTerritoryLinework(fastOverlapLinework, overlappingMasks, false);
        if (fastOverlapRebuild.MissingTerritoryCount != 0 || fastOverlapRebuild.InvalidTerritoryCount != 0 ||
            fastOverlapRebuild.MultiSourceFaceCount == 0 || fastOverlapRebuild.FaceOwnershipAreasMeasured)
            throw new InvalidOperationException("Reconstruction self-test failed: the fast face-ownership audit did not identify shared positive-area source coverage or declare its area breakdown unmeasured.");

        var tripleJunction = CreateTestTerritories(("AA", Rect(0, 0, 1, 1)),
            ("BB", Rect(1, 0, 2, 1)), ("CC", Rect(0, 1, 2, 2)));
        AssertSourceContourReconstruction("three-territory T-junction", tripleJunction, 3, 3);

        var outer = Factory.CreateLinearRing(new[] { new Coordinate(0, 0), new Coordinate(4, 0),
            new Coordinate(4, 4), new Coordinate(0, 4), new Coordinate(0, 0) });
        var inner = Factory.CreateLinearRing(new[] { new Coordinate(1, 1), new Coordinate(1, 2),
            new Coordinate(2, 2), new Coordinate(2, 1), new Coordinate(1, 1) });
        var enclaveMasks = CreateTestTerritories(("AA", Factory.CreatePolygon(outer, new[] { inner })),
            ("BB", Rect(1, 1, 2, 2)));
        AssertSourceContourReconstruction("enclave and interior ring", enclaveMasks, 2, 1);

        var archipelago = Factory.CreateMultiPolygon(new[] { Rect(0, 0, 1, 1), Rect(5, 0, 6, 1) });
        var archipelagoMasks = CreateTestTerritories(("AA", archipelago), ("BB", Rect(1, 0, 2, 1)));
        var archipelagoRebuilt = AssertSourceContourReconstruction("multipolygon archipelago", archipelagoMasks, 2, 1);
        if (PolygonComponentCount(archipelagoRebuilt.Territories["AA"]) != 2)
            throw new InvalidOperationException("Reconstruction self-test failed: a multipolygon island component disappeared.");

        var datelineTerritory = Factory.CreateMultiPolygon(new[] { Rect(179, 0, 180, 1), Rect(-180, 0, -179, 1) });
        var datelineMasks = CreateTestTerritories(("AA", datelineTerritory),
            ("BB", Rect(178, 0, 179, 1)), ("CC", Rect(-179, 0, -178, 1)));
        var datelineRebuilt = AssertSourceContourReconstruction("split antimeridian components", datelineMasks, 3, 2);
        if (PolygonComponentCount(datelineRebuilt.Territories["AA"]) != 2)
            throw new InvalidOperationException("Reconstruction self-test failed: split antimeridian components were joined or lost.");

        var coastBorders = BuildTerritoryBorders(pairedMasks);
        var coastLines = EnumerateLines(UnaryUnionOp.Union(pairedMasks.Values.Select(item => item.Geometry)).Boundary).ToArray();
        var joinedCoast = NodeCoastlinesAtBorderEndpoints(coastLines, coastBorders);
        var borderEndpoints = coastBorders.SelectMany(border => border.SourceLines)
            .SelectMany(line => new[] { line.GetCoordinateN(0), line.GetCoordinateN(line.NumPoints - 1) }).ToArray();
        if (borderEndpoints.Any(endpoint => !joinedCoast.SelectMany(line => line.Coordinates)
                .Any(coordinate => coordinate.Distance(endpoint) <= 1e-12)))
            throw new InvalidOperationException("Reconstruction self-test failed: shared land-border endpoints did not connect to coastline vertices.");
    }

    private static Dictionary<string, TerritorySource> CreateTestTerritories(params (string Code, Geometry Geometry)[] items) =>
        items.ToDictionary(item => item.Code, item => new TerritorySource(item.Code, item.Code,
            Array.Empty<Cell>(), item.Geometry), StringComparer.Ordinal);

    private static Geometry CreateSourceContourLinework(IReadOnlyDictionary<string, TerritorySource> source) =>
        Factory.CreateGeometryCollection(source.Values.SelectMany(item => EnumerateLines(item.Geometry.Boundary))
            .Where(line => !line.IsEmpty && line.NumPoints >= 2).Cast<Geometry>().ToArray());

    private static PolygonizationResult AssertSourceContourReconstruction(string label,
        IReadOnlyDictionary<string, TerritorySource> source, int expectedTerritoryCount, int expectedAdjacencyCount)
    {
        var linework = CreateSourceContourLinework(source);
        var noded = NodeLinework(linework);
        var explicitNetwork = DeduplicateNodedSegments(noded);
        var rebuilt = PolygonizeNodedTerritoryLinework(explicitNetwork.Geometry, source, false,
            requireCompleteSourceAreaCoverage: true);
        if (!explicitNetwork.Diagnostics.NodedGeometryValid || !explicitNetwork.Diagnostics.CanonicalGeometryValid ||
            rebuilt.Territories.Count != expectedTerritoryCount ||
            rebuilt.MissingTerritoryCount != 0 || rebuilt.InvalidTerritoryCount != 0 || rebuilt.UnassignedFaceCount != 0 ||
            rebuilt.Territories.Any(item => !item.Value.IsValid || !item.Value.EqualsTopologically(source[item.Key].Geometry)) ||
            GetTerritoryAdjacencies(rebuilt.Territories).Count != expectedAdjacencyCount)
            throw new InvalidOperationException($"Reconstruction self-test failed: {label} did not preserve source masks, validity, and expected adjacencies.");
        return rebuilt;
    }

    private static async Task GenerateReconstructionAsync(string outDir, Cell[] cells, Edge[] edges,
        bool sourceNetworkOnly = false, bool sourceNetworkTargetedOnly = false)
    {
        var timer = Stopwatch.StartNew();
        var phaseTimer = Stopwatch.StartNew();
        Console.WriteLine("Global reconstruction: building canonical territory masks from the published cells.");
        var territories = cells
            .GroupBy(cell => cell.Territory, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group =>
            {
                var members = group.OrderBy(cell => cell.Id).ToArray();
                Geometry geometry;
                try { geometry = UnaryUnionOp.Union(members.Select(cell => cell.Geometry)); }
                catch { geometry = UnaryUnionOp.Union(members.Select(cell => cell.Geometry.Buffer(0))); }
                if (!geometry.IsValid) geometry = geometry.Buffer(0);
                return new TerritorySource(group.Key, members[0].Owner, members, geometry);
            }, StringComparer.Ordinal);
        Console.WriteLine($"Global reconstruction phase: canonical territory masks={territories.Count}, {phaseTimer.Elapsed.TotalSeconds:F1}s.");
        phaseTimer.Restart();

        if (sourceNetworkOnly)
        {
            await GenerateSourceNetworkAuditAsync(outDir, cells, territories, timer, sourceNetworkTargetedOnly);
            return;
        }

        var selectedCities = territories.ToDictionary(item => item.Key,
            item => item.Value.Cells.Select(cell => new City(cell.Id, cell.Name, cell.Country,
                cell.Latitude, cell.Longitude, cell.Population)).ToList(), StringComparer.Ordinal);
        var rawVoronoiCells = VoronoiLab.BuildRawWorldCells(selectedCities,
            territories.ToDictionary(item => item.Key, item => item.Value.Geometry, StringComparer.Ordinal));
        if (rawVoronoiCells.Count != cells.Length)
            throw new InvalidOperationException($"Raw Voronoi reconstruction returned {rawVoronoiCells.Count} cells for {cells.Length} source cities.");
        Console.WriteLine($"Global reconstruction phase: raw territory-local Voronoi cells={rawVoronoiCells.Count}, {phaseTimer.Elapsed.TotalSeconds:F1}s.");
        phaseTimer.Restart();

        var land = UnaryUnionOp.Union(territories.Values.Select(value => value.Geometry));
        if (!land.IsValid) land = land.Buffer(0);
        var borders = BuildTerritoryBorders(territories);
        var sourceAdjacencies = borders.Select(border => border.Key).ToHashSet(StringComparer.Ordinal);
        var coast = EnumerateLines(land.Boundary).Where(line => line.NumPoints >= 2).ToArray();
        var directBorderKeys = borders.Select(border => border.Key).ToHashSet(StringComparer.Ordinal);

        var sourceCellAreaSum = cells.Sum(cell => SphericalAreaKm2(cell.Geometry));
        var sourceCellUnionArea = SphericalAreaKm2(land);
        var sourceTerritoryAreaSum = territories.Values.Sum(value => SphericalAreaKm2(value.Geometry));
        var sourceValidCells = cells.Count(cell => cell.Geometry.IsValid);
        var sourceEmptyCells = cells.Count(cell => cell.Geometry.IsEmpty);
        var sourceEmptyTerritories = territories.Values.Count(value => value.Geometry.IsEmpty);
        var sourceInvalidTerritories = territories.Values.Count(value => !value.Geometry.IsValid);
        var sourceInvalidCellDetails = cells.Where(cell => !cell.Geometry.IsValid || cell.Geometry.IsEmpty)
            .OrderBy(cell => cell.Id)
            .Select(cell =>
            {
                var validation = cell.Geometry.IsEmpty ? null : new IsValidOp(cell.Geometry).ValidationError;
                var coordinate = validation?.Coordinate;
                return new
                {
                    id = cell.Id,
                    name = cell.Name,
                    territory = cell.Territory,
                    owner = cell.Owner,
                    empty = cell.Geometry.IsEmpty,
                    invalid = !cell.Geometry.IsValid,
                    geometryType = cell.Geometry.GeometryType,
                    validityError = validation?.Message,
                    validityErrorType = validation?.ErrorType.ToString(),
                    validityErrorCoordinate = coordinate is null ? null : new[] { coordinate.X, coordinate.Y }
                };
            })
            .ToArray();
        var sourceSeedAudit = cells.OrderBy(cell => cell.Id).Select(cell =>
        {
            var seed = Factory.CreatePoint(new Coordinate(cell.Longitude, cell.Latitude));
            return new
            {
                cell.Id,
                cell.Name,
                territory = cell.Territory,
                owner = cell.Owner,
                latitude = cell.Latitude,
                longitude = cell.Longitude,
                seedInsideTerritory = territories[cell.Territory].Geometry.Covers(seed),
                seedCoveredByCell = cell.Geometry.Covers(seed)
            };
        }).ToArray();
        var sourceSeedAnomalies = sourceSeedAudit
            .Where(item => !item.seedInsideTerritory || !item.seedCoveredByCell)
            .ToArray();
        var sourceTerritoryOverlaps = BuildTerritoryOverlapDiagnostics(territories.ToDictionary(
            item => item.Key, item => item.Value.Geometry, StringComparer.Ordinal));
        var edgeDiagnostics = BuildMissingCellEdgeDiagnostics(cells, edges, territories, directBorderKeys);
        Console.WriteLine($"Global reconstruction phase: land, shared borders and edge diagnostics={borders.Count} borders / {edgeDiagnostics.Length} missing direct cell edges, {phaseTimer.Elapsed.TotalSeconds:F1}s.");
        var graphDigest = Convert.ToHexString(SHA256.HashData(
            await File.ReadAllBytesAsync(Path.Combine(outDir, "voronoi-graph.json")))).ToLowerInvariant();
        var matchesPreviouslyAuditedGraph = graphDigest == "1a472b806de5fcc68df5271da2e1f4c477fc2657bee7eae94574fe14f19278c7";

        var methodSummaries = new Dictionary<string, object>(StringComparer.Ordinal);
        var reconstructionMethods = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var method in Methods.OrderBy(method => method.Key switch
                 {
                     "adaptive" => 0,
                     "ref40" => 1,
                     _ => 2
                 }))
        {
            var methodTimer = Stopwatch.StartNew();
            var robustIntersectionStart = System.Threading.Interlocked.Read(ref _robustIntersectionFallbackCount);
            var robustDifferenceStart = System.Threading.Interlocked.Read(ref _robustDifferenceFallbackCount);
            var precisionReducedStart = System.Threading.Interlocked.Read(ref _precisionReducedOverlayFallbackCount);
            var sourceLines = borders.ToDictionary(border => border.Key, border => border.SourceLines,
                StringComparer.Ordinal);
            var restoredBorders = new HashSet<string>(StringComparer.Ordinal);
            var locallyRestoredBorders = new HashSet<string>(StringComparer.Ordinal);
            var build = BuildTerritoriesForMethod(method.Key, borders, sourceLines, restoredBorders, coast, territories);
            var changed = ChangedTerritoryAdjacencies(sourceAdjacencies, GetTerritoryAdjacencies(build.Territories));
            var initialPolygonization = build;
            var initialAdjacencyChanges = changed.ToArray();
            PolygonizationResult? recoveryPolygonization = null;
            string[] recoveryAdjacencyChanges = Array.Empty<string>();

            // First attempt a local source-contour fallback around territories whose simplified
            // linework loses a face or changes an adjacency. Shared border linework is restored
            // once for both territories, never independently per polygon.
            var affectedTerritories = changed.SelectMany(pair => new[] { PairA(pair), PairB(pair) })
                .Concat(build.MissingTerritories).Concat(build.InvalidTerritories)
                .Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            var globalSourceFallback = false;
            if (affectedTerritories.Count > 0)
            {
                foreach (var border in borders.Where(border => affectedTerritories.Contains(border.A) || affectedTerritories.Contains(border.B)))
                    if (restoredBorders.Add(border.Key))
                    {
                        locallyRestoredBorders.Add(border.Key);
                        sourceLines[border.Key] = border.SourceLines;
                    }
                if (restoredBorders.Count == borders.Count)
                {
                    // A retry with every original border would have no simplified edge left to
                    // test. Keep the source masks directly and record this as a world fallback.
                    globalSourceFallback = true;
                    build = new PolygonizationResult(
                        territories.ToDictionary(item => item.Key, item => item.Value.Geometry, StringComparer.Ordinal),
                        build.FaceCount, build.UnassignedFaceCount, build.ExcludedWaterFaceCount,
                        Array.Empty<string>(), Array.Empty<string>());
                    changed = Array.Empty<string>();
                }
                else
                {
                    // Recheck after restoring shared source contours around affected territories.
                    // Keep the retry bounded: the world-wide robust union proved prohibitively slow
                    // on this graph, so an incomplete local result falls back to the complete source
                    // mask network below.
                    build = BuildTerritoriesForMethod(method.Key, borders, sourceLines, restoredBorders, coast, territories,
                        allowFullUnionNodingFallback: false);
                    changed = ChangedTerritoryAdjacencies(sourceAdjacencies, GetTerritoryAdjacencies(build.Territories));
                    recoveryPolygonization = build;
                    recoveryAdjacencyChanges = changed.ToArray();
                }
            }

            if (build.MissingTerritoryCount > 0 || build.InvalidTerritoryCount > 0 || changed.Length > 0 ||
                build.UnassignedFaceCount > 0)
            {
                // If the local retry cannot close the graph, preserve the complete source mask
                // directly. A third world-wide polygonization of unchanged source contours is
                // redundant and used to dominate the experimental run time.
                restoredBorders.UnionWith(borders.Select(border => border.Key));
                globalSourceFallback = true;
                build = new PolygonizationResult(
                    territories.ToDictionary(item => item.Key, item => item.Value.Geometry, StringComparer.Ordinal),
                    build.FaceCount, build.UnassignedFaceCount, build.ExcludedWaterFaceCount,
                    Array.Empty<string>(), Array.Empty<string>());
                changed = Array.Empty<string>();
            }

            var emptyClipTerritories = globalSourceFallback
                ? new HashSet<string>(StringComparer.Ordinal)
                : FindEmptyClipTerritories(cells, rawVoronoiCells, build.Territories);
            if (emptyClipTerritories.Count > 0 && !globalSourceFallback)
            {
                foreach (var border in borders.Where(border => emptyClipTerritories.Contains(border.A) || emptyClipTerritories.Contains(border.B)))
                    if (restoredBorders.Add(border.Key)) locallyRestoredBorders.Add(border.Key);
                build = BuildTerritoriesForMethod(method.Key, borders, sourceLines, restoredBorders, coast, territories,
                    allowFullUnionNodingFallback: false);
                recoveryPolygonization = build;
                recoveryAdjacencyChanges = ChangedTerritoryAdjacencies(sourceAdjacencies,
                    GetTerritoryAdjacencies(build.Territories));
                emptyClipTerritories = FindEmptyClipTerritories(cells, rawVoronoiCells, build.Territories);
                if (emptyClipTerritories.Count > 0)
                {
                    // A per-territory polygon replacement would break shared-border identity.
                    // Revert the whole territorial mask network as one coherent fallback.
                    globalSourceFallback = true;
                    restoredBorders.UnionWith(borders.Select(border => border.Key));
                    build = new PolygonizationResult(
                        territories.ToDictionary(item => item.Key, item => item.Value.Geometry, StringComparer.Ordinal),
                        build.FaceCount, build.UnassignedFaceCount, build.ExcludedWaterFaceCount,
                        Array.Empty<string>(), Array.Empty<string>());
                }
            }

            var clips = new List<CellBuild>(cells.Length);
            var completedClipCount = 0;
            foreach (var sourceCell in cells.OrderBy(cell => cell.Id))
            {
                var targetTerritory = build.Territories[sourceCell.Territory];
                var rawCell = rawVoronoiCells[sourceCell.Id];
                // If the territory network falls back to B, retain the accepted B cell
                // geometry as well. Re-clipping every Voronoi cell against those same masks
                // would create a new cell graph while claiming no contour simplification.
                var geometry = globalSourceFallback
                    ? sourceCell.Geometry
                    : SafeIntersection(rawCell, targetTerritory);
                var fallback = globalSourceFallback;
                var geometryRepaired = false;
                if (geometry.IsEmpty)
                {
                    // A city cell may not disappear. Restore that territory and all of its
                    // incident shared borders, then retry this method as a coherent network.
                    geometry = sourceCell.Geometry;
                    fallback = true;
                }
                if (!geometry.IsValid)
                {
                    geometry = geometry.Buffer(0);
                    geometryRepaired = true;
                }
                if (geometry.IsEmpty || !geometry.IsValid)
                {
                    geometry = sourceCell.Geometry.Buffer(0);
                    fallback = true;
                    geometryRepaired = true;
                }
                var sourceSeed = Factory.CreatePoint(new Coordinate(sourceCell.Longitude, sourceCell.Latitude));
                var sourceCovered = sourceCell.Geometry.Covers(sourceSeed);
                var rebuiltCovered = geometry.Covers(sourceSeed);
                var distanceMeters = rebuiltCovered ? 0 : HaversineKm(
                    new Coordinate(sourceCell.Longitude, sourceCell.Latitude),
                    DistanceOp.NearestPoints(geometry, sourceSeed)[0]) * 1000.0;
                var before = SphericalAreaKm2(sourceCell.Geometry);
                var after = SphericalAreaKm2(geometry);
                var comparisonSource = sourceCell.Geometry.IsValid
                    ? sourceCell.Geometry
                    : GeometryFixer.Fix(sourceCell.Geometry);
                var overlapArea = SphericalAreaKm2(SafeIntersection(geometry, comparisonSource));
                var gained = Math.Max(0, after - overlapArea);
                var lost = Math.Max(0, before - overlapArea);
                clips.Add(new CellBuild(sourceCell, geometry, before, after, gained, lost,
                    sourceCovered, rebuiltCovered, distanceMeters, fallback, geometryRepaired, geometry.IsValid));
                completedClipCount++;
                if (completedClipCount % 250 == 0 || completedClipCount == cells.Length)
                    Console.WriteLine($"Global reconstruction {method.Key}: clipped {completedClipCount}/{cells.Length} cells; elapsed={methodTimer.Elapsed.TotalMinutes:F1} min.");
            }

            var checkpointFeatures = clips.Select(item => (object)new
            {
                type = "Feature",
                properties = new
                {
                    id = item.Cell.Id,
                    name = item.Cell.Name,
                    territoryCode = item.Cell.Territory,
                    ownerCode = item.Cell.Owner,
                    valid = item.Valid
                },
                geometry = GeometryToGeoJsonObject(item.Geometry)
            }).ToArray();
            var checkpointPath = Path.Combine(outDir, $"global-frontier-reconstruction-{method.Key}.geojson");
            var checkpointText = JsonSerializer.Serialize(new
            {
                type = "FeatureCollection",
                name = $"World Conquest reconstructed cells · {method.Key}",
                metadata = new
                {
                    method = method.Key,
                    label = method.Label,
                    status = "geometry-built-metrics-pending",
                    cellCount = clips.Count,
                    territoryCount = build.Territories.Count,
                    validCellCount = clips.Count(item => item.Valid),
                    topologyValidated = false
                },
                features = checkpointFeatures
            });
            await File.WriteAllTextAsync(checkpointPath, checkpointText);
            Console.WriteLine($"Global reconstruction {method.Key}: geometry checkpoint saved ({clips.Count:N0} cells, {new FileInfo(checkpointPath).Length:N0} bytes); full quality metrics pending.");

            var emptyCells = clips.Count(item => item.Geometry.IsEmpty);
            var invalidCells = clips.Count(item => !item.Valid);
            var cellFallbacks = clips.Count(item => item.LocalFallback);
            var cellGeometryRepairs = clips.Count(item => item.GeometryRepaired);
            Console.WriteLine($"Global reconstruction {method.Key}: unioning rebuilt cells by territory.");
            var cellUnionTimer = Stopwatch.StartNew();
            var rebuiltCellUnionByTerritory = clips.GroupBy(item => item.Cell.Territory, StringComparer.Ordinal)
                .ToDictionary(group => group.Key,
                    group => UnaryUnionOp.Union(group.Select(item => item.Geometry)), StringComparer.Ordinal);
            Console.WriteLine($"Global reconstruction {method.Key}: per-territory cell unions completed in {cellUnionTimer.Elapsed.TotalMinutes:F1} min.");
            var cellCoverageGaps = new Dictionary<string, double>(StringComparer.Ordinal);
            var cellAreaGains = new Dictionary<string, double>(StringComparer.Ordinal);
            var cellOverlaps = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var territory in territories)
            {
                var cellUnion = rebuiltCellUnionByTerritory[territory.Key];
                var targetArea = SphericalAreaKm2(build.Territories[territory.Key]);
                var cellUnionArea = SphericalAreaKm2(cellUnion);
                var coveredArea = SphericalAreaKm2(SafeIntersection(build.Territories[territory.Key], cellUnion));
                cellCoverageGaps[territory.Key] = Math.Max(0, targetArea - coveredArea);
                cellAreaGains[territory.Key] = Math.Max(0, cellUnionArea - coveredArea);
                var sum = clips.Where(item => item.Cell.Territory == territory.Key).Sum(item => item.RebuiltAreaKm2);
                cellOverlaps[territory.Key] = Math.Max(0, sum - cellUnionArea);
            }

            Console.WriteLine($"Global reconstruction {method.Key}: unioning rebuilt world cells.");
            var worldCellUnionTimer = Stopwatch.StartNew();
            var rebuiltWorld = UnaryUnionOp.Union(rebuiltCellUnionByTerritory.Values);
            Console.WriteLine($"Global reconstruction {method.Key}: world cell union completed in {worldCellUnionTimer.Elapsed.TotalMinutes:F1} min.");
            // These are sums of per-territory differences, not a de-duplicated global overlay.
            // That avoids the global multi-polygon intersection which stalled the prior run.
            var worldGained = cellAreaGains.Values.Sum();
            var worldLost = cellCoverageGaps.Values.Sum();
            var rebuiltCellAreaSum = clips.Sum(item => item.RebuiltAreaKm2);
            var rebuiltCellOverlapArea = Math.Max(0, rebuiltCellAreaSum - SphericalAreaKm2(rebuiltWorld));
            var sourceCellOverlapArea = Math.Max(0, sourceCellAreaSum - sourceCellUnionArea);
            var sourceCellAdjacencies = edges.Select(edge => CellPairKey(edge.A, edge.B)).ToHashSet(StringComparer.Ordinal);
            Console.WriteLine($"Global reconstruction {method.Key}: measuring rebuilt cell adjacencies.");
            var cellAdjacencyTimer = Stopwatch.StartNew();
            var rebuiltAdjacencies = BuildCellAdjacencies(clips);
            Console.WriteLine($"Global reconstruction {method.Key}: cell adjacency audit completed in {cellAdjacencyTimer.Elapsed.TotalMinutes:F1} min.");
            var lostCellAdjacencies = sourceCellAdjacencies.Except(rebuiltAdjacencies).OrderBy(key => key, StringComparer.Ordinal).ToArray();
            var createdCellAdjacencies = rebuiltAdjacencies.Except(sourceCellAdjacencies).OrderBy(key => key, StringComparer.Ordinal).ToArray();
            var rebuiltTerritoryAdjacencies = GetTerritoryAdjacencies(build.Territories)
                .ToHashSet(StringComparer.Ordinal);
            var territoryAdjacencyChanges = ChangedTerritoryAdjacencies(sourceAdjacencies, rebuiltTerritoryAdjacencies);
            var rebuiltTerritoryOverlaps = BuildTerritoryOverlapDiagnostics(build.Territories);
            // The four current methods simplify land borders only; coastline input is preserved
            // by construction. This is an invariant, not an independently measured coast overlay.
            const double coastDeviationKm = 0;
            const string coastBoundaryMetricStatus = "unchanged-by-construction";
            const string coastBoundaryMetricNote = "Coastlines are not simplified in this land-border experiment; no independent coast quality result is claimed.";
            var sourceSeedCoveredCount = clips.Count(item => item.SourceSeedCovered);
            var rebuiltSeedCoveredCount = clips.Count(item => item.RebuiltSeedCovered);

            var territoryMetrics = territories.Values.OrderBy(value => value.Code, StringComparer.Ordinal)
                .Select(territory =>
                {
                    var before = SphericalAreaKm2(territory.Geometry);
                    var after = SphericalAreaKm2(build.Territories[territory.Code]);
                    var overlap = globalSourceFallback
                        ? before
                        : SphericalAreaKm2(SafeIntersection(build.Territories[territory.Code], territory.Geometry));
                    return new
                    {
                        territory = territory.Code,
                        owner = territory.Owner,
                        cellCount = territory.Cells.Length,
                        areaBeforeKm2 = before,
                        areaAfterKm2 = after,
                        gainedKm2 = Math.Max(0, after - overlap),
                        lostKm2 = Math.Max(0, before - overlap),
                        relativeAreaChange = before == 0 ? 0 : (after - before) / before,
                        cellCoverageGapKm2 = cellCoverageGaps[territory.Code],
                        cellOverlapKm2 = cellOverlaps[territory.Code]
                    };
                }).ToArray();

            var features = clips.Select(item => (object)new
            {
                type = "Feature",
                properties = new
                {
                    id = item.Cell.Id,
                    name = item.Cell.Name,
                    country = item.Cell.Country,
                    territoryCode = item.Cell.Territory,
                    ownerCode = item.Cell.Owner,
                    latitude = item.Cell.Latitude,
                    longitude = item.Cell.Longitude,
                    population = item.Cell.Population,
                    areaBeforeKm2 = item.SourceAreaKm2,
                    areaAfterKm2 = item.RebuiltAreaKm2,
                    gainedKm2 = item.GainedAreaKm2,
                    lostKm2 = item.LostAreaKm2,
                    relativeAreaChange = item.SourceAreaKm2 == 0 ? 0 : (item.RebuiltAreaKm2 - item.SourceAreaKm2) / item.SourceAreaKm2,
                    sourceSeedCovered = item.SourceSeedCovered,
                    rebuiltSeedCovered = item.RebuiltSeedCovered,
                    seedDistanceMeters = item.SeedDistanceMeters,
                    localFallback = item.LocalFallback,
                    geometryRepaired = item.GeometryRepaired,
                    globalSourceMaskFallback = globalSourceFallback,
                    valid = item.Valid
                },
                geometry = GeometryToGeoJsonObject(item.Geometry)
            }).ToArray();

            var methodSummary = new
            {
                method = method.Key,
                label = method.Label,
                cellCount = clips.Count,
                territoryCount = build.Territories.Count,
                emptyCellCount = emptyCells,
                invalidCellCount = invalidCells,
                invalidTerritoryCount = build.InvalidTerritoryCount,
                missingTerritoryCount = build.MissingTerritoryCount,
                unassignedPolygonFaceCount = build.UnassignedFaceCount,
                excludedWaterFaceCount = build.ExcludedWaterFaceCount,
                polygonizedFaceCount = build.FaceCount,
                initialPolygonization = new
                {
                    faceCount = initialPolygonization.FaceCount,
                    assignedTerritoryCount = initialPolygonization.Territories.Count,
                    missingTerritories = initialPolygonization.MissingTerritories,
                    invalidTerritories = initialPolygonization.InvalidTerritories,
                    unassignedFaceCount = initialPolygonization.UnassignedFaceCount,
                    excludedWaterFaceCount = initialPolygonization.ExcludedWaterFaceCount,
                    changedTerritoryAdjacencies = initialAdjacencyChanges
                },
                recoveryPolygonization = recoveryPolygonization is null ? null : new
                {
                    faceCount = recoveryPolygonization.FaceCount,
                    assignedTerritoryCount = recoveryPolygonization.Territories.Count,
                    missingTerritories = recoveryPolygonization.MissingTerritories,
                    invalidTerritories = recoveryPolygonization.InvalidTerritories,
                    unassignedFaceCount = recoveryPolygonization.UnassignedFaceCount,
                    excludedWaterFaceCount = recoveryPolygonization.ExcludedWaterFaceCount,
                    changedTerritoryAdjacencies = recoveryAdjacencyChanges
                },
                worldGainedKm2 = worldGained,
                worldLostKm2 = worldLost,
                cellGainedKm2 = clips.Sum(item => item.GainedAreaKm2),
                cellLostKm2 = clips.Sum(item => item.LostAreaKm2),
                sourceCellAreaSumKm2 = sourceCellAreaSum,
                sourceCellUnionAreaKm2 = sourceCellUnionArea,
                sourceCellOverlapAreaKm2 = sourceCellOverlapArea,
                rebuiltCellAreaSumKm2 = rebuiltCellAreaSum,
                rebuiltCellOverlapAreaKm2 = rebuiltCellOverlapArea,
                cellOverlapAreaChangeKm2 = rebuiltCellOverlapArea - sourceCellOverlapArea,
                relativeCellAreaChangeMaximum = clips.Select(item => item.SourceAreaKm2 == 0 ? 0 : Math.Abs(item.RebuiltAreaKm2 - item.SourceAreaKm2) / item.SourceAreaKm2).DefaultIfEmpty(0).Max(),
                sourceSeedCoveredCount,
                rebuiltSeedCoveredCount,
                seedCoverageWorsenedCount = clips.Count(item => item.SourceSeedCovered && !item.RebuiltSeedCovered),
                seedCoverageImprovedCount = clips.Count(item => !item.SourceSeedCovered && item.RebuiltSeedCovered),
                coastBoundarySymmetricDifferenceKm = coastDeviationKm,
                coastBoundaryMetricStatus,
                coastBoundaryMetricNote,
                worldAreaComparisonMethod = "sum of per-territory cell-union differences; not a de-duplicated global overlay",
                sourceLandComponentCount = PolygonComponentCount(land),
                rebuiltLandComponentCount = PolygonComponentCount(rebuiltWorld),
                sourceLandHoleCount = PolygonHoleCount(land),
                rebuiltLandHoleCount = PolygonHoleCount(rebuiltWorld),
                sourceTerritoryHoleCount = territories.Values.Sum(value => PolygonHoleCount(value.Geometry)),
                rebuiltTerritoryHoleCount = build.Territories.Values.Sum(PolygonHoleCount),
                sourceTerritoryAdjacencyCount = sourceAdjacencies.Count,
                rebuiltTerritoryAdjacencyCount = rebuiltTerritoryAdjacencies.Count,
                rebuiltTerritoryOverlapPairCount = rebuiltTerritoryOverlaps.Length,
                rebuiltTerritoryOverlapPairwiseAreaKm2 = rebuiltTerritoryOverlaps.Sum(item => item.AreaKm2),
                rebuiltTerritoryOverlaps,
                territoryAdjacencyLost = ChangedTerritoryAdjacencies(sourceAdjacencies, rebuiltTerritoryAdjacencies)
                    .Where(key => key.StartsWith("lost:", StringComparison.Ordinal))
                    .Select(key => key[5..]).OrderBy(key => key, StringComparer.Ordinal).ToArray(),
                territoryAdjacencyCreated = ChangedTerritoryAdjacencies(sourceAdjacencies, rebuiltTerritoryAdjacencies)
                    .Where(key => key.StartsWith("created:", StringComparison.Ordinal))
                    .Select(key => key[8..]).OrderBy(key => key, StringComparer.Ordinal).ToArray(),
                sourceCellAdjacencyCount = sourceCellAdjacencies.Count,
                rebuiltCellAdjacencyCount = rebuiltAdjacencies.Count,
                cellAdjacencyLostCount = lostCellAdjacencies.Length,
                cellAdjacencyCreatedCount = createdCellAdjacencies.Length,
                cellAdjacencyLost = lostCellAdjacencies,
                cellAdjacencyCreated = createdCellAdjacencies,
                locallyRestoredBorderCount = locallyRestoredBorders.Count,
                locallyRestoredBorders = locallyRestoredBorders.OrderBy(key => key, StringComparer.Ordinal).ToArray(),
                sourceContourBorderCount = restoredBorders.Count,
                globalSourceContourFallback = globalSourceFallback,
                globalSourceContourFallbackReason = globalSourceFallback
                    ? "Direct and locally restored polygonization did not close the territory graph; canonical Reconstruction B territory masks and B cell geometries were retained, so no contour simplification was accepted."
                    : null,
                indexedLineNodingApplied = true,
                fullUnionNodingFallback = build.FullUnionNodingFallback,
                cellFallbackCount = cellFallbacks,
                cellGeometryRepairCount = cellGeometryRepairs,
                sourceMaskCellFallbackCount = cellFallbacks,
                sourceCellGeometryFallbackCount = cellFallbacks,
                cellsRegeneratedFromVoronoiCount = clips.Count - cellFallbacks,
                cellsIdenticalToSourceGeometryCount = clips.Count(item => item.Geometry.EqualsExact(item.Cell.Geometry)),
                cellsChangedFromSourceGeometryCount = clips.Count(item => !item.Geometry.EqualsExact(item.Cell.Geometry)),
                contourSimplificationAccepted = !globalSourceFallback,
                cellReconstructionMethod = globalSourceFallback
                    ? "Canonical Reconstruction B cell geometries retained after territorial network fallback"
                    : "Delaunay-backed planar Voronoi per geographic territory, clipped to the accepted territory mask",
                topologyValidated = !globalSourceFallback &&
                    clips.Count == cells.Length && emptyCells == 0 && invalidCells == 0 &&
                    build.Territories.Count == territories.Count && build.MissingTerritoryCount == 0 &&
                    build.InvalidTerritoryCount == 0 && build.UnassignedFaceCount == 0 &&
                    lostCellAdjacencies.Length == 0 && createdCellAdjacencies.Length == 0 &&
                    territoryAdjacencyChanges.Length == 0 && rebuiltTerritoryOverlaps.Length == 0 &&
                    cellCoverageGaps.Values.Sum() <= 1e-4 && cellOverlaps.Values.Sum() <= 1e-4 &&
                    coastDeviationKm <= 0.01 &&
                    clips.All(item => !item.SourceSeedCovered || item.RebuiltSeedCovered),
                topologyValidationFailureReasons = BuildTopologyValidationFailureReasons(
                    globalSourceFallback, cellFallbacks, clips.Count, cells.Length, emptyCells, invalidCells,
                    territories.Count, build, lostCellAdjacencies.Length, createdCellAdjacencies.Length,
                    territoryAdjacencyChanges, rebuiltTerritoryOverlaps.Length,
                    cellCoverageGaps.Values.Sum(), cellOverlaps.Values.Sum(), coastDeviationKm,
                    clips.Count(item => item.SourceSeedCovered && !item.RebuiltSeedCovered)),
                deterministicOrdering = "territories, border keys, cells and adjacency pairs sorted ordinally / by stable id",
                territoryMetrics,
                elapsedMilliseconds = methodTimer.ElapsedMilliseconds,
                robustIntersectionFallbackCount = System.Threading.Interlocked.Read(ref _robustIntersectionFallbackCount) - robustIntersectionStart,
                robustDifferenceFallbackCount = System.Threading.Interlocked.Read(ref _robustDifferenceFallbackCount) - robustDifferenceStart,
                precisionReducedOverlayFallbackCount = System.Threading.Interlocked.Read(ref _precisionReducedOverlayFallbackCount) - precisionReducedStart,
                peakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64
            };

            var filename = $"global-frontier-reconstruction-{method.Key}.geojson";
            var output = Path.Combine(outDir, filename);
            var geometryText = JsonSerializer.Serialize(features.Select(feature => feature));
            var sha = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(geometryText))).ToLowerInvariant();
            var metadataWithHash = JsonNode.Parse(JsonSerializer.Serialize(methodSummary)!);
            metadataWithHash!["geometrySha256"] = sha;
            var text = JsonSerializer.Serialize(new
            {
                type = "FeatureCollection",
                name = $"World Conquest reconstructed cells · {method.Key}",
                metadata = metadataWithHash,
                features
            });
            await File.WriteAllTextAsync(output, text);
            methodSummaries[method.Key] = methodSummary;
            reconstructionMethods[method.Key] = new
            {
                file = filename,
                sizeBytes = new FileInfo(output).Length,
                geometrySha256 = sha,
                artifactSha256 = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant()
            };
            Console.WriteLine($"Reconstructed {method.Key}: cells={clips.Count}, territories={build.Territories.Count}, valid={clips.Count(item => item.Valid)}/{clips.Count}, locally restored borders={locallyRestoredBorders.Count}, source-contour borders={restoredBorders.Count}, indexed line noding=true, full-union noding fallback={build.FullUnionNodingFallback}, global fallback={globalSourceFallback}, {methodTimer.Elapsed.TotalSeconds:F1}s, {new FileInfo(output).Length:N0} bytes.");
        }

        var fusionDiagnostics = ReadFusionDiagnostics(outDir);
        var summary = new
        {
            schema = "world-conquest.global-frontier-reconstruction.v1",
            generatedUtc = DateTime.UtcNow.ToString("O"),
            source = new
            {
                cellCount = cells.Length,
                territoryCount = territories.Count,
                politicalOwnerCount = cells.Select(cell => cell.Owner).Distinct(StringComparer.Ordinal).Count(),
                graphEdgeCount = edges.Length,
                graphSha256 = graphDigest,
                sourceValidCellCount = sourceValidCells,
                sourceEmptyCellCount = sourceEmptyCells,
                sourceInvalidCellCount = cells.Count(cell => !cell.Geometry.IsValid),
                sourceInvalidCells = sourceInvalidCellDetails,
                sourceInvalidTerritoryCount = sourceInvalidTerritories,
                sourceEmptyTerritoryCount = sourceEmptyTerritories,
                sourceSeedInsideTerritoryCount = sourceSeedAudit.Count(item => item.seedInsideTerritory),
                sourceSeedOutsideTerritoryCount = sourceSeedAudit.Count(item => !item.seedInsideTerritory),
                sourceSeedCoveredByCellCount = sourceSeedAudit.Count(item => item.seedCoveredByCell),
                sourceSeedOutsideCellCount = sourceSeedAudit.Count(item => !item.seedCoveredByCell),
                sourceSeedInsideTerritoryOutsideCellCount = sourceSeedAudit.Count(item => item.seedInsideTerritory && !item.seedCoveredByCell),
                sourceSeedAnomalies,
                sourceLandAreaKm2 = sourceCellUnionArea,
                sumCellAreaKm2 = sourceCellAreaSum,
                cellOverlapAreaKm2 = Math.Max(0, sourceCellAreaSum - sourceCellUnionArea),
                sumTerritoryAreaKm2 = sourceTerritoryAreaSum,
                territoryOverlapAreaKm2 = Math.Max(0, sourceTerritoryAreaSum - sourceCellUnionArea),
                sourceTerritoryOverlapPairwiseAreaKm2 = sourceTerritoryOverlaps.Sum(item => item.AreaKm2),
                sourceTerritoryOverlapPairCount = sourceTerritoryOverlaps.Length,
                sourceTerritoryOverlaps,
                landComponentCount = PolygonComponentCount(land),
                landHoleCount = PolygonHoleCount(land),
                territoryHoleCount = territories.Values.Sum(value => PolygonHoleCount(value.Geometry)),
                territoryAdjacencyCount = sourceAdjacencies.Count,
                borderPairCount = borders.Count,
                coastlineLineComponentCount = coast.Length,
                historicalSelectionCount = 9894,
                currentSelectedCityCount = cells.Length,
                additionalSelectedCity = new { id = 13157454L, name = "Al-Juwain", country = "SA", latitude = 17.53756, longitude = 42.85038, population = 3500 },
                saudiSelectedCountChange = "105 to 106 between Sep 5 and Sep 14 artifacts; selection snapshots were generated from live GeoNames candidates, with no archived cities500.zip to identify the exact upstream row change",
                matchedVerifiedTerritoryAudit = matchesPreviouslyAuditedGraph ? new
                {
                    emptyCells = 0,
                    invalidCells = 0,
                    zeroNeighbourCells = 138,
                    oneNeighbourCells = 153,
                    seedOutsideNaturalEarthTerritory = 373,
                    seedInsideTerritoryOutsideCell = 0,
                    connectedComponents = 207,
                    coverageWarnings = 0,
                    auditRun = "Sep 14 territory audit; source graph SHA-256 matches exactly",
                    currentDirectNtsAuditNote = sourceInvalidCellDetails.Length > 0
                        ? "The current direct NTS validity check found source cell(s) not reported by the historical audit; current direct metrics and IDs above are authoritative for this reconstruction run."
                        : "Current direct NTS validity check agrees with the historical empty/invalid-cell counts."
                } : null,
                missingDirectCellBoundaryEdgeCount = edgeDiagnostics.Length,
                missingDirectCellBoundaryEdges = edgeDiagnostics,
                jurisdictionModel = "territoryCode defines geometry; ownerCode defines political ownership",
                seedAuditReference = "Current graph digest was already matched to the Sep 14 territory audit; this run rechecks geometry directly."
            },
            junctions = new
            {
                detectedNearbyCandidateCount = fusionDiagnostics.NearbyPairCount,
                potentialRedundantPairCount = fusionDiagnostics.PotentialRedundantPairCount,
                potentialRedundantClusterCount = fusionDiagnostics.PotentialRedundantClusterCount,
                preservedDistinctPairCount = fusionDiagnostics.PreservedDistinctPairCount,
                belgiumLuxembourgReference = ReadBelgiumLuxembourgReference(outDir),
                fusionAppliedCount = 0,
                fusionRule = "A pair is only a potential redundancy when the endpoints are on opposite territory sides, both incident internal edges are transverse and at least 0.5 km long, and the same two territory/cell-edge incidence signature recurs. Project one shared anchor onto the original contour, rebuild every incident cell, then accept only if no source cell or territory adjacency is lost/created and no new empty/invalid/overlapping cell appears.",
                fusionRuleStatus = "The worldwide classifier marks repeated opposite-side transverse incidence clusters for a topology rebuild test and preserves distinct incidence signatures. It does not apply a fusion unless that local rebuild passes the source-adjacency and validity checks."
            },
            methods = methodSummaries,
            files = reconstructionMethods,
            elapsedMilliseconds = timer.ElapsedMilliseconds,
            peakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64
        };
        await File.WriteAllTextAsync(Path.Combine(outDir, "global-frontier-reconstruction-summary.json"),
            JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Global reconstruction completed: {territories.Count} territories, {cells.Length} city cells, missing direct cell-line edges={edgeDiagnostics.Length}, {timer.Elapsed.TotalMinutes:F1} min.");
    }

    private static async Task GenerateSourceNetworkAuditAsync(string outDir, Cell[] cells,
        IReadOnlyDictionary<string, TerritorySource> territories, Stopwatch totalTimer,
        bool targetedOnly)
    {
        if (targetedOnly)
        {
            await GenerateTargetedSourceNetworkAuditAsync(outDir, cells, territories, totalTimer);
            return;
        }
        var path = Path.Combine(outDir, "global-frontier-source-network-audit.json");
        const double worldAuditBudgetMinutes = 21;
        var completedExperiments = new List<object>();
        var phaseDurations = new Dictionary<string, long>(StringComparer.Ordinal);
        object? source = null;
        object? sourceMaskCoverage = null;
        object? activeDiagnostics = null;
        object? latestMeasurementCheckpoint = null;
        var auditStartedUtc = DateTime.UtcNow;

        async Task Save(string status, string? activePhase = null)
        {
            var snapshot = new
            {
                schema = "world-conquest.global-frontier-source-network-audit.v3",
                status,
                startedUtc = auditStartedUtc.ToString("O"),
                updatedUtc = DateTime.UtcNow.ToString("O"),
                method = "world comparison: current shared-border/coast network after noding/deduplication versus noded/dissolved complete territory contours",
                measurementPolicy = new
                {
                    areaMembershipPrecisionFloorKm2 = AreaMembershipPrecisionFloorKm2,
                    territoryOverlapDiagnosticThresholdKm2 = TerritoryOverlapDiagnosticThresholdKm2,
                    faceMembershipRule = "Assign only when the measured face-minus-mask area is within the stated areal floor; no coordinate snapping or endpoint movement is applied.",
                    adjacencyRule = "A territory pair is adjacent when boundary intersection contains a positive-length linear component longer than 1e-10 coordinate degrees; point-only contacts are excluded."
                },
                source,
                sourceMaskCoverage,
                activePhase,
                activeDiagnostics,
                latestMeasurementCheckpoint,
                completedExperiments,
                phaseDurationsMilliseconds = phaseDurations,
                elapsedMilliseconds = totalTimer.ElapsedMilliseconds,
                processPeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64
            };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
        }

        await Save("world-source-network-preparation");
        Console.WriteLine("Source network comparison: preparing source-mask and cell-union diagnostics.");
        var sourcePhase = Stopwatch.StartNew();
        var sourcePrepPhase = Stopwatch.StartNew();
        var borders = BuildTerritoryBorders(territories);
        phaseDurations["construct_exact_shared_borders"] = sourcePrepPhase.ElapsedMilliseconds;
        Console.WriteLine($"Source network preparation: exact shared-border intersections complete; pairs={borders.Count}, components={borders.Sum(border => border.SourceLines.Length)}, elapsed={sourcePrepPhase.Elapsed.TotalSeconds:F1}s.");
        activeDiagnostics = new { stage = "exact-shared-borders-built", pairCount = borders.Count,
            componentCount = borders.Sum(border => border.SourceLines.Length) };
        await Save("exact-shared-borders-built");

        sourcePrepPhase.Restart();
        var land = UnaryUnionOp.Union(territories.Values.Select(value => value.Geometry));
        phaseDurations["union_territory_masks"] = sourcePrepPhase.ElapsedMilliseconds;
        Console.WriteLine($"Source network preparation: territory-mask union complete; components={PolygonComponentCount(land)}, holes={PolygonHoleCount(land)}, elapsed={sourcePrepPhase.Elapsed.TotalSeconds:F1}s.");
        activeDiagnostics = new { stage = "territory-mask-union-built", components = PolygonComponentCount(land),
            holes = PolygonHoleCount(land) };
        await Save("territory-mask-union-built");

        sourcePrepPhase.Restart();
        var coast = EnumerateLines(land.Boundary).Where(line => line.NumPoints >= 2).ToArray();
        var currentLinework = BuildUnmodifiedSharedBorderAndCoastLinework(borders, coast);
        phaseDurations["build_current_border_and_coast_linework"] = sourcePrepPhase.ElapsedMilliseconds;
        Console.WriteLine($"Source network preparation: coast extraction and endpoint connection complete; coast components={coast.Length}, input components={currentLinework.NumGeometries}, elapsed={sourcePrepPhase.Elapsed.TotalSeconds:F1}s.");

        var sourceAdjacencies = borders.Select(border => border.Key).ToHashSet(StringComparer.Ordinal);
        sourcePrepPhase.Restart();
        var sourceOverlaps = BuildTerritoryOverlapDiagnostics(territories.ToDictionary(item => item.Key,
            item => item.Value.Geometry, StringComparer.Ordinal));
        var sourceMaskAreaSum = territories.Values.Sum(value => SphericalAreaKm2(value.Geometry));
        phaseDurations["source_mask_overlap_audit"] = sourcePrepPhase.ElapsedMilliseconds;
        Console.WriteLine($"Source network preparation: source-mask overlap audit complete; pairs={sourceOverlaps.Length}, elapsed={sourcePrepPhase.Elapsed.TotalSeconds:F1}s.");

        Geometry? sourceCellUnion = null;
        string? sourceCellUnionError = null;
        object? sourceCellUnionConflictContext = null;
        sourcePrepPhase.Restart();
        try { sourceCellUnion = UnaryUnionOp.Union(cells.Select(cell => cell.Geometry)); }
        catch (Exception error)
        {
            sourceCellUnionError = $"{error.GetType().Name}: {error.Message}";
            sourceCellUnionConflictContext = FindCellBoundariesNearTopologyConflict(cells, error.Message);
        }
        phaseDurations["aggregate_source_cell_union_audit"] = sourcePrepPhase.ElapsedMilliseconds;
        Console.WriteLine($"Source network preparation: aggregate source-cell union finished; succeeded={sourceCellUnion is not null}, elapsed={sourcePrepPhase.Elapsed.TotalSeconds:F1}s.");
        sourceMaskCoverage = new
        {
            invalidMaskCodes = territories.Values.Where(value => value.Geometry.IsEmpty || !value.Geometry.IsValid).Select(value => value.Code).ToArray(),
            invalidCellCount = cells.Count(cell => cell.Geometry.IsEmpty || !cell.Geometry.IsValid),
            sourceMaskAreaSumKm2 = sourceMaskAreaSum,
            sourceMaskUnionAreaKm2 = SphericalAreaKm2(land),
            sourceMaskOverlapAreaSumKm2 = Math.Max(0, sourceMaskAreaSum - SphericalAreaKm2(land)),
            sourceMaskOverlapPairCount = sourceOverlaps.Length,
            largestSourceMaskOverlaps = sourceOverlaps.Take(100),
            sourceMaskUnionComponents = PolygonComponentCount(land),
            sourceMaskUnionInteriorRings = PolygonHoleCount(land),
            sourceCellUnionSucceeded = sourceCellUnion is not null,
            sourceCellUnionError,
            sourceCellUnionConflictContext,
            sourceCellUnionSymmetricDifferenceFromTerritoryMaskUnionKm2 = sourceCellUnion is null ? (double?)null :
                SphericalAreaKm2(SafeDifference(land, sourceCellUnion)) + SphericalAreaKm2(SafeDifference(sourceCellUnion, land)),
            overlapDefinition = "Positive-area intersection of source territory masks, reported in km2. This audit does not use a tolerance to repair ownership."
        };
        sourcePrepPhase.Restart();
        var endpointDiagnostics = DiagnoseSourceBorderEndpointContacts(borders, coast);
        phaseDurations["border_endpoint_contact_diagnostics"] = sourcePrepPhase.ElapsedMilliseconds;
        Console.WriteLine($"Source network preparation: border endpoint contacts audited; elapsed={sourcePrepPhase.Elapsed.TotalSeconds:F1}s.");
        source = new
        {
            cellCount = cells.Length,
            territoryCount = territories.Count,
            sharedBorderPairCount = borders.Count,
            sharedBorderComponentCount = borders.Sum(border => border.SourceLines.Length),
            coastComponentCount = coast.Length,
            currentLineworkComponentCount = currentLinework.NumGeometries,
            sourceLandComponentCount = PolygonComponentCount(land),
            sourceLandHoleCount = PolygonHoleCount(land),
            sourceAdjacencyDefinition = "Territory-boundary intersection contains a positive-length linear component longer than 1e-10 coordinate degrees; point-only contacts are excluded.",
            sourceAdjacencyCount = sourceAdjacencies.Count,
            borderEndpointContacts = endpointDiagnostics.Summary,
            baselineRun = new
            {
                runId = 46203855148,
                headSha = "f3058bdbdf1c8fba28d7a056ab35a6a48d9fa971",
                polygonizedFaceCount = 5433,
                assignedTerritories = 182,
                missingTerritories = 61,
                missingTerritoryCodes = new[] { "AD", "AF", "AL", "AT", "BA", "BE", "BF", "BG", "BO", "BT", "BY", "CF", "CG", "CM", "CZ", "DJ", "DZ", "EH", "ET", "GE", "GF", "GH", "GM", "HU", "IQ", "KG", "LA", "LB", "LI", "LR", "LS", "LU", "LV", "MA", "MD", "ME", "MK", "ML", "MN", "NA", "NE", "NP", "PL", "PS", "PY", "RO", "RS", "RW", "SH", "SI", "SK", "SN", "SO", "SS", "SZ", "TD", "TG", "UG", "UY", "XK", "ZW" },
                invalidTerritories = 0,
                unassignedFaces = 0,
                dangleCount = 3142,
                dangleLengthDegrees = 1973.5747992983252,
                cutEdgeCount = 1751,
                cutEdgeLengthDegrees = 2965.174538749024,
                invalidRingCount = 894,
                invalidRingLengthDegrees = 78.66712063188507,
                reconstructedAdjacencies = 10,
                baselineSourceArtifactId = 15287061723
            }
        };
        phaseDurations["source_masks_borders_overlap_and_endpoint_audit"] = sourcePhase.ElapsedMilliseconds;
        Console.WriteLine($"Source network comparison: masks={territories.Count}, exact shared pairs={borders.Count}, current linework={currentLinework.NumGeometries}, overlap pairs={sourceOverlaps.Length}, cell union success={sourceCellUnion is not null}, preparation={sourcePhase.Elapsed.TotalSeconds:F1}s.");
        await Save("world-source-network-ready");

        async Task<T> RunBoundedPhase<T>(string name, Func<T> operation, TimeSpan preferredLimit)
        {
            var remaining = TimeSpan.FromMinutes(worldAuditBudgetMinutes) - totalTimer.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                activeDiagnostics = new { stage = "world-audit-budget-exhausted", lastCompletedPhases = phaseDurations };
                await Save("execution-budget-exhausted", name);
                throw new TimeoutException($"Source network world comparison exhausted its {worldAuditBudgetMinutes:F0}-minute execution budget before '{name}'. Checkpoint: {path}.");
            }
            var timeout = remaining < preferredLimit ? remaining : preferredLimit;
            activeDiagnostics = new { stage = "phase-started", phase = name, timeoutMilliseconds = timeout.TotalMilliseconds,
                processPeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64 };
            Console.WriteLine($"Source network comparison phase started: {name}; limit={timeout.TotalMinutes:F1}min.");
            await Save("phase-running", name);
            var phaseTimer = Stopwatch.StartNew();
            try
            {
                var task = Task.Run(operation);
                var result = await task.WaitAsync(timeout);
                phaseDurations[name] = phaseTimer.ElapsedMilliseconds;
                Console.WriteLine($"Source network comparison phase completed: {name}; elapsed={phaseTimer.Elapsed.TotalSeconds:F1}s, peak memory={Process.GetCurrentProcess().PeakWorkingSet64} bytes.");
                activeDiagnostics = new { stage = "phase-complete", phase = name, elapsedMilliseconds = phaseTimer.ElapsedMilliseconds,
                    processPeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64 };
                await Save("phase-complete", name);
                return result;
            }
            catch (TimeoutException error)
            {
                phaseDurations[name] = phaseTimer.ElapsedMilliseconds;
                activeDiagnostics = new { stage = "phase-timeout", phase = name, timeoutMilliseconds = timeout.TotalMilliseconds,
                    elapsedMilliseconds = phaseTimer.ElapsedMilliseconds, lastError = error.Message };
                await Save("phase-timeout", name);
                throw new TimeoutException($"Source network phase '{name}' exceeded {timeout.TotalMinutes:F1} minutes. Checkpoint: {path}.", error);
            }
            catch (Exception error)
            {
                phaseDurations[name] = phaseTimer.ElapsedMilliseconds;
                activeDiagnostics = new { stage = "phase-failed", phase = name, elapsedMilliseconds = phaseTimer.ElapsedMilliseconds,
                    errorType = error.GetType().Name, error.Message };
                await Save("phase-failed", name);
                throw;
            }
        }

        SourceNetworkTrial BuildTrial(string name, Geometry network, NodedSegmentDiagnostics noding,
            bool strictOwnership)
        {
            var timer = Stopwatch.StartNew();
            var polygonization = PolygonizeNodedTerritoryLinework(network, territories, false, strictOwnership);
            var rebuiltAdjacencies = GetTerritoryAdjacencies(polygonization.Territories);
            var changed = ChangedTerritoryAdjacencies(sourceAdjacencies, rebuiltAdjacencies);
            return new SourceNetworkTrial(name, noding, polygonization, changed,
                rebuiltAdjacencies.OrderBy(value => value, StringComparer.Ordinal).ToArray(), timer.ElapsedMilliseconds);
        }

        async Task<object> TrialReportAsync(SourceNetworkTrial trial, string phasePrefix)
        {
            var outputOverlaps = await RunBoundedPhase($"{phasePrefix}.output-overlap-diagnostics",
                () => BuildTerritoryOverlapDiagnostics(trial.Polygonization.Territories), TimeSpan.FromMinutes(4));
            latestMeasurementCheckpoint = new
            {
                method = trial.Name,
                stage = "output-overlap-diagnostics-complete",
                outputOverlapPairCount = outputOverlaps.Length,
                largestOutputOverlaps = outputOverlaps.Take(100)
            };
            await Save("measurement-checkpoint", $"{phasePrefix}.output-overlap-diagnostics");

            var totalGainedAreaKm2 = 0.0;
            var totalLostAreaKm2 = 0.0;
            var topologicallyEqualTerritoryCount = 0;
            var territoryChanges = await RunBoundedPhase($"{phasePrefix}.territory-surface-comparisons", () =>
            {
                var timer = Stopwatch.StartNew();
                var output = new List<object>(territories.Count);
                var processed = 0;
                foreach (var sourceTerritory in territories.Values.OrderBy(value => value.Code, StringComparer.Ordinal))
                {
                    trial.Polygonization.Territories.TryGetValue(sourceTerritory.Code, out var rebuilt);
                    var sourceArea = SphericalAreaKm2(sourceTerritory.Geometry);
                    var rebuiltArea = rebuilt is null ? 0 : SphericalAreaKm2(rebuilt);
                    var intersectionArea = rebuilt is null ? 0 : SphericalAreaKm2(SafeIntersection(sourceTerritory.Geometry, rebuilt));
                    var gainedAreaResidual = rebuiltArea - intersectionArea;
                    var lostAreaResidual = sourceArea - intersectionArea;
                    var gainedArea = Math.Max(0, gainedAreaResidual);
                    var lostArea = Math.Max(0, lostAreaResidual);
                    var topologicallyEqual = rebuilt is not null && gainedArea == 0 && lostArea == 0 &&
                        rebuilt.EqualsTopologically(sourceTerritory.Geometry);
                    if (topologicallyEqual) topologicallyEqualTerritoryCount++;
                    totalGainedAreaKm2 += gainedArea;
                    totalLostAreaKm2 += lostArea;
                    output.Add(new
                    {
                        territory = sourceTerritory.Code,
                        owner = sourceTerritory.Owner,
                        sourceAreaKm2 = sourceArea,
                        reconstructedAreaKm2 = rebuiltArea,
                        intersectionAreaKm2 = intersectionArea,
                        gainedAreaKm2 = gainedArea,
                        lostAreaKm2 = lostArea,
                        gainedAreaArithmeticResidualKm2 = Math.Min(0, gainedAreaResidual),
                        lostAreaArithmeticResidualKm2 = Math.Min(0, lostAreaResidual),
                        topologicallyEqual,
                        valid = rebuilt?.IsValid ?? false,
                        sourceComponents = PolygonComponentCount(sourceTerritory.Geometry),
                        reconstructedComponents = rebuilt is null ? 0 : PolygonComponentCount(rebuilt),
                        sourceInteriorRings = PolygonHoleCount(sourceTerritory.Geometry),
                        reconstructedInteriorRings = rebuilt is null ? 0 : PolygonHoleCount(rebuilt),
                        incidentSourceAdjacencyCount = borders.Count(border => border.A == sourceTerritory.Code || border.B == sourceTerritory.Code)
                    });
                    processed++;
                    if (processed % 25 == 0 || processed == territories.Count)
                    {
                        Console.WriteLine($"Source network report {trial.Name}: territory surface comparisons {processed}/{territories.Count}; elapsed={timer.Elapsed.TotalSeconds:F1}s, cumulative gain={totalGainedAreaKm2:F6}km2, loss={totalLostAreaKm2:F6}km2.");
                        latestMeasurementCheckpoint = new
                        {
                            method = trial.Name,
                            stage = "territory-surface-comparisons-running",
                            processedTerritories = processed,
                            totalTerritories = territories.Count,
                            cumulativeGainedAreaKm2 = totalGainedAreaKm2,
                            cumulativeLostAreaKm2 = totalLostAreaKm2,
                            topologicallyEqualTerritoryCount,
                            territoryComparisons = output.ToArray()
                        };
                    }
                }
                return output.ToArray();
            }, TimeSpan.FromMinutes(6));
            latestMeasurementCheckpoint = new
            {
                method = trial.Name,
                stage = "territory-surface-comparisons-complete",
                territoryCount = territoryChanges.Length,
                totalGainedAreaKm2,
                totalLostAreaKm2,
                topologicallyEqualTerritoryCount,
                territoryComparisons = territoryChanges
            };
            await Save("measurement-checkpoint", $"{phasePrefix}.territory-surface-comparisons");

            var world = await RunBoundedPhase($"{phasePrefix}.world-union-and-area-comparison", () =>
            {
                Geometry? rebuiltWorld = null;
                string? error = null;
                try { rebuiltWorld = UnaryUnionOp.Union(trial.Polygonization.Territories.Values); }
                catch (Exception exception) { error = $"{exception.GetType().Name}: {exception.Message}"; }
                if (rebuiltWorld is null)
                    return (Geometry: (Geometry?)null, Error: error, AreaKm2: (double?)null,
                        GainedAreaKm2: (double?)null, LostAreaKm2: (double?)null, Components: (int?)null, InteriorRings: (int?)null);
                var rebuiltArea = SphericalAreaKm2(rebuiltWorld);
                var intersectionArea = SphericalAreaKm2(SafeIntersection(rebuiltWorld, land));
                return (Geometry: (Geometry?)rebuiltWorld, Error: error, AreaKm2: (double?)rebuiltArea,
                    GainedAreaKm2: (double?)Math.Max(0, rebuiltArea - intersectionArea),
                    LostAreaKm2: (double?)Math.Max(0, SphericalAreaKm2(land) - intersectionArea),
                    Components: (int?)PolygonComponentCount(rebuiltWorld),
                    InteriorRings: (int?)PolygonHoleCount(rebuiltWorld));
            }, TimeSpan.FromMinutes(5));
            latestMeasurementCheckpoint = new
            {
                method = trial.Name,
                stage = "world-union-and-area-comparison-complete",
                succeeded = world.Geometry is not null,
                error = world.Error,
                areaKm2 = world.AreaKm2,
                gainedAreaKm2 = world.GainedAreaKm2,
                lostAreaKm2 = world.LostAreaKm2,
                components = world.Components,
                interiorRings = world.InteriorRings
            };
            await Save("measurement-checkpoint", $"{phasePrefix}.world-union-and-area-comparison");

            var coastlineDifferenceKm = await RunBoundedPhase($"{phasePrefix}.coastline-symmetric-difference",
                () => world.Geometry is null ? (double?)null : BoundarySymmetricDifferenceLengthKm(land, world.Geometry),
                TimeSpan.FromMinutes(3));
            latestMeasurementCheckpoint = new
            {
                method = trial.Name,
                stage = "coastline-symmetric-difference-complete",
                coastlineDifferenceKm,
                territoryCount = territoryChanges.Length,
                totalGainedAreaKm2,
                totalLostAreaKm2,
                topologicallyEqualTerritoryCount
            };
            await Save("measurement-checkpoint", $"{phasePrefix}.coastline-symmetric-difference");

            return new
            {
                method = trial.Name,
                noding = trial.Noding,
                polygonization = new
                {
                    faceCount = trial.Polygonization.FaceCount,
                    assignedTerritoryCount = trial.Polygonization.Territories.Count,
                    missingTerritories = trial.Polygonization.MissingTerritories,
                    invalidTerritories = trial.Polygonization.InvalidTerritories,
                    unassignedFaceCount = trial.Polygonization.UnassignedFaceCount,
                    excludedWaterFaceCount = trial.Polygonization.ExcludedWaterFaceCount,
                    multiSourceCoverageFaceCount = trial.Polygonization.MultiSourceFaceCount,
                    multiSourceCoverageAreaDegrees2 = trial.Polygonization.MultiSourceFaceAreaDegrees2,
                    partialSourceCoverageFaceCount = trial.Polygonization.PartialSourceCoverageFaceCount,
                    ambiguousSourceOwnershipFaceCount = trial.Polygonization.AmbiguousSourceOwnershipFaceCount,
                    ambiguousSourceOwnershipTerritories = trial.Polygonization.AmbiguousSourceOwnershipTerritories,
                    areaMembershipPrecisionFloorKm2 = AreaMembershipPrecisionFloorKm2,
                    areaMembershipPrecisionFloorPairCount = trial.Polygonization.AreaMembershipPrecisionFloorPairCount,
                    areaMembershipPrecisionFloorResidualKm2 = trial.Polygonization.AreaMembershipPrecisionFloorResidualKm2,
                    faceOwnershipAreasMeasured = trial.Polygonization.FaceOwnershipAreasMeasured,
                    faceOwnershipIssueCount = trial.Polygonization.FaceOwnershipIssueCount,
                    faceOwnershipIssueDetailsTruncated = trial.Polygonization.FaceOwnershipIssueCount > (trial.Polygonization.FaceOwnershipIssues?.Length ?? 0),
                    faceOwnershipIssues = (trial.Polygonization.FaceOwnershipIssues ?? Array.Empty<FaceOwnershipIssue>()).Select(issue => new
                    {
                        faceIndex = issue.FaceIndex,
                        kind = issue.Kind,
                        areaDegrees2 = issue.AreaDegrees2,
                        areaKm2 = issue.AreaKm2,
                        centroidLongitude = issue.CentroidLongitude,
                        centroidLatitude = issue.CentroidLatitude,
                        fullyCoveringTerritories = issue.FullyCoveringTerritories,
                        areaCoveredTerritories = issue.AreaCoveredTerritories,
                        positiveOverlapTerritories = issue.PositiveOverlapTerritories,
                        positiveOverlapAreasMeasured = issue.PositiveOverlapAreasMeasured,
                        positiveOverlaps = issue.PositiveOverlaps.Select(overlap => new
                        {
                            territory = overlap.Territory,
                            intersectionAreaDegrees2 = overlap.IntersectionAreaDegrees2,
                            fractionOfFace = overlap.FractionOfFace,
                            faceOutsideMaskAreaDegrees2 = overlap.FaceOutsideMaskAreaDegrees2,
                            faceOutsideMaskAreaKm2 = overlap.FaceOutsideMaskAreaKm2,
                            areaCoveredWithinArealThreshold = overlap.AreaCoveredWithinArealThreshold,
                            areaMembershipPrecisionFloorKm2 = overlap.AreaMembershipPrecisionFloorKm2,
                            differenceError = overlap.DifferenceError
                        }),
                        faceValid = issue.FaceValid,
                        faceValidityError = issue.FaceValidityError,
                        envelope = issue.Envelope,
                        coverageEvaluationErrors = issue.CoverageEvaluationErrors
                    }),
                    dangleCount = trial.Polygonization.DangleCount,
                    dangleLengthDegrees = trial.Polygonization.DangleLength,
                    cutEdgeCount = trial.Polygonization.CutEdgeCount,
                    cutEdgeLengthDegrees = trial.Polygonization.CutEdgeLength,
                    invalidRingCount = trial.Polygonization.InvalidRingCount,
                    invalidRingLengthDegrees = trial.Polygonization.InvalidRingLength,
                    faceExtractionMilliseconds = trial.Polygonization.FaceExtractionMilliseconds,
                    attributionMilliseconds = trial.Polygonization.AttributionMilliseconds,
                    outputValidationMilliseconds = trial.Polygonization.OutputValidationMilliseconds,
                    sourceAdjacencyCount = sourceAdjacencies.Count,
                    reconstructedAdjacencyCount = trial.ReconstructedAdjacencies.Length,
                    changedAdjacencies = trial.ChangedAdjacencies,
                    territoryOverlapChanges = BuildTerritoryOverlapChangeDiagnostics(sourceOverlaps, outputOverlaps),
                    outputOverlapPairCount = outputOverlaps.Length,
                    largestOutputOverlaps = outputOverlaps.Take(100),
                    rebuiltWorldUnionSucceeded = world.Geometry is not null,
                    rebuiltWorldUnionError = world.Error,
                    rebuiltWorldUnionAreaKm2 = world.AreaKm2,
                    gainedWorldAreaKm2 = world.GainedAreaKm2,
                    lostWorldAreaKm2 = world.LostAreaKm2,
                    rebuiltWorldComponents = world.Components,
                    rebuiltWorldInteriorRings = world.InteriorRings,
                    coastlineSymmetricDifferenceKm = coastlineDifferenceKm,
                    territoryGeometryComparisons = territoryChanges
                },
                trialElapsedMilliseconds = trial.Polygonization.FaceExtractionMilliseconds + trial.Polygonization.AttributionMilliseconds +
                    trial.Polygonization.OutputValidationMilliseconds,
                processPeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64
            };
        }

        try
        {
            var currentNoded = await RunBoundedPhase("A.current-network.robust-noding",
                () => NodeLinework(currentLinework), TimeSpan.FromMinutes(5));
            var currentNodingStats = DiagnoseNodedSegments(currentNoded);
            activeDiagnostics = new { stage = "A-current-network-noded", currentNodingStats };
            await Save("A-current-network-noded");

            var explicitDeduplication = await RunBoundedPhase("A.current-network.exact-deduplicate-and-line-merge",
                () => DeduplicateNodedSegments(currentNoded), TimeSpan.FromMinutes(4));
            var currentNtsUnion = await RunBoundedPhase("A.current-network.nts-unary-union-dissolution",
                () => UnaryUnionOp.Union(currentNoded), TimeSpan.FromMinutes(5));
            var networkComparison = await RunBoundedPhase("A.current-network.compare-explicit-and-nts-line-sets",
                () =>
                {
                    var explicitFingerprint = FingerprintNodedSegments(explicitDeduplication.Geometry);
                    var ntsFingerprint = FingerprintNodedSegments(currentNtsUnion);
                    return new NodedNetworkComparison(explicitFingerprint, ntsFingerprint,
                        explicitFingerprint == ntsFingerprint);
                }, TimeSpan.FromMinutes(2));
            var networksEquivalent = networkComparison.ExactAtomicSegmentSetsEqual;
            activeDiagnostics = new
            {
                stage = "A-current-network-dissolved",
                currentNodingStats,
                explicitDeduplication = explicitDeduplication.Diagnostics,
                explicitDeduplicationFingerprint = networkComparison.Explicit,
                ntsUnionFingerprint = networkComparison.NtsUnion,
                ntsUnionComponents = currentNtsUnion.NumGeometries,
                explicitAndNtsNetworksTopologicallyEqual = networksEquivalent
            };
            await Save("A-current-network-dissolved");

            var currentTrial = await RunBoundedPhase("A.current-network.polygonize-and-attribute",
                () => BuildTrial("A-current-network-exact-dedup", explicitDeduplication.Geometry,
                    explicitDeduplication.Diagnostics, strictOwnership: false), TimeSpan.FromMinutes(8));
            var currentMetrics = await TrialReportAsync(currentTrial, "A.current-network");
            var currentReport = new
            {
                baseline = "Original shared-border/coast source audit from run #46203855148, preserved above for comparison.",
                currentNetworkNodeDiagnostics = currentNodingStats,
                explicitDeduplication = explicitDeduplication.Diagnostics,
                explicitDeduplicationFingerprint = networkComparison.Explicit,
                ntsUnionNodeDiagnostics = DiagnoseNodedSegments(currentNtsUnion),
                ntsUnionFingerprint = networkComparison.NtsUnion,
                explicitAndNtsNetworksTopologicallyEqual = networksEquivalent,
                currentNtsUnionComponents = currentNtsUnion.NumGeometries,
                polygonization = currentMetrics
            };
            completedExperiments.Add(currentReport);
            await Save("A-current-network-complete");

            if (!networksEquivalent)
            {
                var ntsTrial = await RunBoundedPhase("A.current-network.nts-union-polygonize-and-attribute",
                    () => BuildTrial("A-current-network-nts-unary-union", currentNtsUnion,
                        DiagnoseNodedSegments(currentNtsUnion), strictOwnership: false), TimeSpan.FromMinutes(8));
                var ntsMetrics = await TrialReportAsync(ntsTrial, "A.current-network.nts-union");
                completedExperiments.Add(new { method = "A-current-network-nts-unary-union", polygonization = ntsMetrics });
                await Save("A-current-network-nts-union-complete");
            }

            var sourceContours = await RunBoundedPhase("B.extract-complete-source-rings",
                () => CreateSourceContourLinework(territories), TimeSpan.FromMinutes(3));
            activeDiagnostics = new { stage = "B-source-contours-extracted", lineComponents = sourceContours.NumGeometries };
            await Save("B-source-contours-extracted");
            var contourNoded = await RunBoundedPhase("B.full-contours.robust-noding",
                () => NodeLinework(sourceContours), TimeSpan.FromMinutes(5));
            var contourNodingStats = DiagnoseNodedSegments(contourNoded);
            var contourDeduplicated = await RunBoundedPhase("B.full-contours.exact-deduplicate-and-line-merge",
                () => DeduplicateNodedSegments(contourNoded), TimeSpan.FromMinutes(4));
            var contourNtsUnion = await RunBoundedPhase("B.full-contours.nts-unary-union-dissolution",
                () => UnaryUnionOp.Union(contourNoded), TimeSpan.FromMinutes(5));
            var contourNetworkComparison = await RunBoundedPhase("B.full-contours.compare-explicit-and-nts-line-sets",
                () =>
                {
                    var explicitFingerprint = FingerprintNodedSegments(contourDeduplicated.Geometry);
                    var ntsFingerprint = FingerprintNodedSegments(contourNtsUnion);
                    return new NodedNetworkComparison(explicitFingerprint, ntsFingerprint,
                        explicitFingerprint == ntsFingerprint);
                }, TimeSpan.FromMinutes(2));
            var contourNetworksEquivalent = contourNetworkComparison.ExactAtomicSegmentSetsEqual;
            activeDiagnostics = new
            {
                stage = "B-source-contours-dissolved",
                sourceRingComponents = sourceContours.NumGeometries,
                contourNodingStats,
                explicitDeduplication = contourDeduplicated.Diagnostics,
                explicitDeduplicationFingerprint = contourNetworkComparison.Explicit,
                ntsUnionFingerprint = contourNetworkComparison.NtsUnion,
                ntsUnionComponents = contourNtsUnion.NumGeometries,
                explicitAndNtsNetworksTopologicallyEqual = contourNetworksEquivalent
            };
            await Save("B-source-contours-dissolved");

            var contourTrial = await RunBoundedPhase("B.full-contours.polygonize-strictly-attribute-and-validate",
                () => BuildTrial("B-full-source-contours-nts-unary-union", contourNtsUnion,
                    DiagnoseNodedSegments(contourNtsUnion), strictOwnership: true), TimeSpan.FromMinutes(8));
            var contourMetrics = await TrialReportAsync(contourTrial, "B.full-contours");
            completedExperiments.Add(new
            {
                method = "B-full-source-contours-nts-unary-union",
                sourceRingComponentCount = sourceContours.NumGeometries,
                robustNodedSegmentDiagnostics = contourNodingStats,
                explicitDeduplication = contourDeduplicated.Diagnostics,
                explicitDeduplicationFingerprint = contourNetworkComparison.Explicit,
                explicitAndNtsNetworksTopologicallyEqual = contourNetworksEquivalent,
                ntsUnionFingerprint = contourNetworkComparison.NtsUnion,
                ntsUnionComponents = contourNtsUnion.NumGeometries,
                polygonization = contourMetrics
            });
            await Save("B-full-source-contours-complete");
            await Save("completed");
            Console.WriteLine($"Source network world comparison complete: methods={completedExperiments.Count}, elapsed={totalTimer.Elapsed.TotalMinutes:F1}min, report={path}.");
        }
        catch
        {
            if (File.Exists(path)) await Save("interrupted-with-diagnostics");
            throw;
        }
    }

    private sealed record SourceNetworkTrial(string Name, NodedSegmentDiagnostics Noding,
        PolygonizationResult Polygonization, string[] ChangedAdjacencies, string[] ReconstructedAdjacencies,
        long PolygonizationMilliseconds);

    private static async Task GenerateTargetedSourceNetworkAuditAsync(string outDir, Cell[] cells,
        IReadOnlyDictionary<string, TerritorySource> territories, Stopwatch totalTimer)
    {
        var targetSets = new (string Name, string[] Codes)[]
        {
            ("western-europe", new[] { "AD", "BE", "CH", "DE", "ES", "FR", "LU", "NL", "PT" }),
            ("balkans-central-europe", new[] { "AL", "AT", "BA", "BG", "HR", "HU", "IT", "ME", "MK", "RO", "RS", "SI", "SK", "XK" }),
            ("central-east-africa", new[] { "CF", "CD", "CG", "CM", "GA", "GQ", "KE", "NG", "RW", "SS", "TD", "TZ", "UG" }),
            ("south-america", new[] { "AR", "BO", "BR", "CL", "PY", "UY" }),
            ("isolated-france", new[] { "FR" }),
            ("isolated-germany", new[] { "DE" }),
            ("isolated-netherlands", new[] { "NL" }),
            ("isolated-chad", new[] { "TD" }),
            ("isolated-rwanda", new[] { "RW" })
        };
        var priorMissing = new HashSet<string>(new[]
        {
            "AD", "AF", "AL", "AT", "BA", "BE", "BF", "BG", "BO", "BT", "BY", "CF", "CG", "CM", "CZ", "DJ", "DZ", "EH", "ET", "GE", "GF", "GH", "GM", "HU", "IQ", "KG", "LA", "LB", "LI", "LR", "LS", "LU", "LV", "MA", "MD", "ME", "MK", "ML", "MN", "NA", "NE", "NP", "PL", "PS", "PY", "RO", "RS", "RW", "SH", "SI", "SK", "SN", "SO", "SS", "SZ", "TD", "TG", "UG", "UY", "XK", "ZW"
        }, StringComparer.Ordinal);
        var results = new List<object>();
        object? activeDiagnostics = null;
        object? sourceMaskCoverage = null;
        var path = Path.Combine(outDir, "global-frontier-source-network-targeted-audit.json");

        async Task Save(string status, string? activeCase = null)
        {
            var snapshot = new
            {
                schema = "world-conquest.global-frontier-source-network-targeted-audit.v1",
                status,
                generatedUtc = DateTime.UtcNow.ToString("O"),
                activeCase,
                activeDiagnostics,
                sourceMaskCoverage,
                priorWorldMissingTerritoryTargets = priorMissing.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
                completedCases = results,
                elapsedMilliseconds = totalTimer.ElapsedMilliseconds,
                processPeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64
            };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
        }

        await Save("world-source-mask-coverage-running");
        Console.WriteLine("Source network targeted audit: checking collective source-mask coverage and overlaps.");
        var sourceCoverageTimer = Stopwatch.StartNew();
        var sourceMaskUnion = UnaryUnionOp.Union(territories.Values.Select(value => value.Geometry));
        Geometry? sourceCellUnion = null;
        string? sourceCellUnionError = null;
        object? sourceCellUnionConflictContext = null;
        try { sourceCellUnion = UnaryUnionOp.Union(cells.Select(cell => cell.Geometry)); }
        catch (Exception error)
        {
            sourceCellUnionError = $"{error.GetType().Name}: {error.Message}";
            sourceCellUnionConflictContext = FindCellBoundariesNearTopologyConflict(cells, error.Message);
        }
        var sourceMaskOverlapPairs = BuildTerritoryOverlapDiagnostics(territories.ToDictionary(item => item.Key,
            item => item.Value.Geometry, StringComparer.Ordinal));
        var sourceMaskAreaSum = territories.Values.Sum(value => SphericalAreaKm2(value.Geometry));
        var sourceCellAreaSum = cells.Sum(cell => SphericalAreaKm2(cell.Geometry));
        sourceMaskCoverage = new
        {
            territoryMaskCount = territories.Count,
            emptyTerritoryMaskCount = territories.Count(item => item.Value.Geometry.IsEmpty),
            invalidTerritoryMaskCodes = territories.Values.Where(value => !value.Geometry.IsValid).Select(value => value.Code).ToArray(),
            invalidSourceCellCount = cells.Count(cell => cell.Geometry.IsEmpty || !cell.Geometry.IsValid),
            invalidSourceCells = cells.Where(cell => cell.Geometry.IsEmpty || !cell.Geometry.IsValid)
                .OrderBy(cell => cell.Id).Select(cell =>
                {
                    var validation = cell.Geometry.IsEmpty ? null : new IsValidOp(cell.Geometry).ValidationError;
                    var coordinate = validation?.Coordinate;
                    return new
                    {
                        id = cell.Id,
                        name = cell.Name,
                        territory = cell.Territory,
                        owner = cell.Owner,
                        country = cell.Country,
                        empty = cell.Geometry.IsEmpty,
                        invalid = !cell.Geometry.IsValid,
                        geometryType = cell.Geometry.GeometryType,
                        validityError = validation?.Message,
                        validityErrorType = validation?.ErrorType.ToString(),
                        validityErrorCoordinate = coordinate is null ? null : new[] { coordinate.X, coordinate.Y }
                    };
                }).ToArray(),
            territoryMaskComponents = territories.Values.Sum(value => PolygonComponentCount(value.Geometry)),
            territoryMaskInteriorRings = territories.Values.Sum(value => PolygonHoleCount(value.Geometry)),
            territoryMaskAreaSumKm2 = sourceMaskAreaSum,
            territoryMaskUnionAreaKm2 = SphericalAreaKm2(sourceMaskUnion),
            territoryMaskOverlapAreaSumKm2 = Math.Max(0, sourceMaskAreaSum - SphericalAreaKm2(sourceMaskUnion)),
            territoryMaskOverlapPairCount = sourceMaskOverlapPairs.Length,
            largestTerritoryMaskOverlaps = sourceMaskOverlapPairs,
            territoryMaskUnionComponents = PolygonComponentCount(sourceMaskUnion),
            territoryMaskUnionInteriorRings = PolygonHoleCount(sourceMaskUnion),
            sourceCellAreaSumKm2 = sourceCellAreaSum,
            sourceCellUnionSucceeded = sourceCellUnion is not null,
            sourceCellUnionError,
            sourceCellUnionConflictContext,
            sourceCellUnionAreaKm2 = sourceCellUnion is null ? (double?)null : SphericalAreaKm2(sourceCellUnion),
            sourceCellUnionComponents = sourceCellUnion is null ? (int?)null : PolygonComponentCount(sourceCellUnion),
            sourceCellUnionInteriorRings = sourceCellUnion is null ? (int?)null : PolygonHoleCount(sourceCellUnion),
            territoryMaskVsSourceCellUnionSymmetricDifferenceKm2 = sourceCellUnion is null ? (double?)null :
                SphericalAreaKm2(SafeDifference(sourceMaskUnion, sourceCellUnion)) +
                SphericalAreaKm2(SafeDifference(sourceCellUnion, sourceMaskUnion)),
            gapReference = "The published cell union is the independent geometric reference available inside this repository; no external global land mask is used to classify source-mask gaps."
        };
        Console.WriteLine($"Source network targeted audit: mask-overlap pairs={sourceMaskOverlapPairs.Length}, global cell union success={sourceCellUnion is not null}, elapsed={sourceCoverageTimer.Elapsed.TotalSeconds:F1}s.");
        await Save("world-source-mask-coverage-complete");
        await Save("targeted-cases-running");
        foreach (var targetSet in targetSets)
        {
            var caseTimer = Stopwatch.StartNew();
            var selected = targetSet.Codes.Where(territories.ContainsKey).Distinct(StringComparer.Ordinal)
                .OrderBy(code => code, StringComparer.Ordinal)
                .ToDictionary(code => code, code => territories[code], StringComparer.Ordinal);
            if (selected.Count == 0) continue;
            Console.WriteLine($"Source network targeted case {targetSet.Name}: masks={selected.Count}, previously missing={selected.Keys.Count(priorMissing.Contains)}.");
            await Save("case-running", targetSet.Name);

            var phase = Stopwatch.StartNew();
            var borders = BuildTerritoryBorders(selected);
            var land = UnaryUnionOp.Union(selected.Values.Select(value => value.Geometry));
            var coast = EnumerateLines(land.Boundary).Where(line => line.NumPoints >= 2).ToArray();
            var currentLines = BuildUnmodifiedSharedBorderAndCoastLinework(borders, coast);
            var expectedAdjacencies = borders.Select(border => border.Key).ToHashSet(StringComparer.Ordinal);
            var overlapPairs = BuildTerritoryOverlapDiagnostics(selected.ToDictionary(item => item.Key,
                item => item.Value.Geometry, StringComparer.Ordinal));
            var sourceAreaSum = selected.Values.Sum(value => SphericalAreaKm2(value.Geometry));
            var landArea = SphericalAreaKm2(land);
            var constructionMs = phase.ElapsedMilliseconds;
            Console.WriteLine($"Source network targeted case {targetSet.Name}: current linework={currentLines.NumGeometries}, border pairs={borders.Count}, coast components={coast.Length}, source overlaps={overlapPairs.Length}, mask construction={constructionMs}ms.");

            phase.Restart();
            var currentNoded = NodeLinework(currentLines);
            var currentNoding = DiagnoseNodedSegments(currentNoded);
            var currentNodingMs = phase.ElapsedMilliseconds;
            Console.WriteLine($"Source network targeted case {targetSet.Name}: current noding={currentNodingMs}ms, atomic segments={currentNoding.AtomicSegmentCount}, duplicate occurrences={currentNoding.DuplicateSegmentOccurrenceCount}.");
            activeDiagnostics = new
            {
                stage = "current-noded",
                caseName = targetSet.Name,
                maskCount = selected.Count,
                currentLineworkComponents = currentLines.NumGeometries,
                borderPairCount = borders.Count,
                coastComponents = coast.Length,
                currentNodingMilliseconds = currentNodingMs,
                currentNoding
            };
            await Save("current-noded", targetSet.Name);

            SourceNetworkTrial Trial(string name, Geometry network, NodedSegmentDiagnostics noding,
                bool requireCompleteSourceAreaCoverage = false)
            {
                var timer = Stopwatch.StartNew();
                var polygonization = PolygonizeNodedTerritoryLinework(network, selected, false, requireCompleteSourceAreaCoverage);
                var adjacencies = GetTerritoryAdjacencies(polygonization.Territories);
                var changed = ChangedTerritoryAdjacencies(expectedAdjacencies, adjacencies);
                Console.WriteLine($"Source network targeted case {targetSet.Name}/{name}: faces={polygonization.FaceCount}, assigned={polygonization.Territories.Count}/{selected.Count}, missing={polygonization.MissingTerritoryCount}, invalid={polygonization.InvalidTerritoryCount}, dangles={polygonization.DangleCount}, cut={polygonization.CutEdgeCount}, invalid rings={polygonization.InvalidRingCount}, changed adjacencies={changed.Length}, polygonization={timer.ElapsedMilliseconds}ms.");
                activeDiagnostics = new
                {
                    stage = "network-polygonized",
                    caseName = targetSet.Name,
                    method = name,
                    noding,
                    polygonizationMilliseconds = timer.ElapsedMilliseconds,
                    faces = polygonization.FaceCount,
                    assignedTerritories = polygonization.Territories.Count,
                    missingTerritories = polygonization.MissingTerritories,
                    invalidTerritories = polygonization.InvalidTerritories,
                    unassignedFaces = polygonization.UnassignedFaceCount,
                    multiSourceCoverageFaces = polygonization.MultiSourceFaceCount,
                    partialSourceCoverageFaces = polygonization.PartialSourceCoverageFaceCount,
                    ambiguousSourceOwnershipFaces = polygonization.AmbiguousSourceOwnershipFaceCount,
                    ambiguousSourceOwnershipTerritories = polygonization.AmbiguousSourceOwnershipTerritories,
                    areaMembershipPrecisionFloorKm2 = AreaMembershipPrecisionFloorKm2,
                    areaMembershipPrecisionFloorPairCount = polygonization.AreaMembershipPrecisionFloorPairCount,
                    areaMembershipPrecisionFloorResidualKm2 = polygonization.AreaMembershipPrecisionFloorResidualKm2,
                    faceOwnershipAreasMeasured = polygonization.FaceOwnershipAreasMeasured,
                    faceOwnershipIssueCount = polygonization.FaceOwnershipIssueCount,
                    faceOwnershipIssueDetailsTruncated = polygonization.FaceOwnershipIssueCount > (polygonization.FaceOwnershipIssues?.Length ?? 0),
                    faceOwnershipIssues = (polygonization.FaceOwnershipIssues ?? Array.Empty<FaceOwnershipIssue>()).Select(issue => new
                    {
                        faceIndex = issue.FaceIndex,
                        kind = issue.Kind,
                        areaDegrees2 = issue.AreaDegrees2,
                        areaKm2 = issue.AreaKm2,
                        centroidLongitude = issue.CentroidLongitude,
                        centroidLatitude = issue.CentroidLatitude,
                        fullyCoveringTerritories = issue.FullyCoveringTerritories,
                        areaCoveredTerritories = issue.AreaCoveredTerritories,
                        positiveOverlapTerritories = issue.PositiveOverlapTerritories,
                        positiveOverlapAreasMeasured = issue.PositiveOverlapAreasMeasured,
                        positiveOverlaps = issue.PositiveOverlaps.Select(overlap => new
                        {
                            territory = overlap.Territory,
                            intersectionAreaDegrees2 = overlap.IntersectionAreaDegrees2,
                            fractionOfFace = overlap.FractionOfFace,
                            faceOutsideMaskAreaDegrees2 = overlap.FaceOutsideMaskAreaDegrees2,
                            faceOutsideMaskAreaKm2 = overlap.FaceOutsideMaskAreaKm2,
                            areaCoveredWithinArealThreshold = overlap.AreaCoveredWithinArealThreshold,
                            areaMembershipPrecisionFloorKm2 = overlap.AreaMembershipPrecisionFloorKm2,
                            differenceError = overlap.DifferenceError
                        }),
                        faceValid = issue.FaceValid,
                        faceValidityError = issue.FaceValidityError,
                        envelope = issue.Envelope,
                        coverageEvaluationErrors = issue.CoverageEvaluationErrors
                    }),
                    dangles = polygonization.DangleCount,
                    cutEdges = polygonization.CutEdgeCount,
                    invalidRings = polygonization.InvalidRingCount,
                    changedAdjacencies = changed
                };
                return new SourceNetworkTrial(name, noding, polygonization, changed,
                    adjacencies.OrderBy(value => value, StringComparer.Ordinal).ToArray(), timer.ElapsedMilliseconds);
            }

            var currentTrial = Trial("current-network", currentNoded, currentNoding);
            await Save("current-polygonized", targetSet.Name);

            var explicitlyDeduplicated = DeduplicateNodedSegments(currentNoded);
            var deduplicatedTrial = Trial("current-network-explicit-dedup", explicitlyDeduplicated.Geometry, explicitlyDeduplicated.Diagnostics);
            await Save("current-network-deduplicated", targetSet.Name);

            phase.Restart();
            activeDiagnostics = new { stage = "current-network-unary-union-running", caseName = targetSet.Name,
                inputAtomicSegments = currentNoding.AtomicSegmentCount, currentNoding.DuplicateSegmentOccurrenceCount };
            await Save("current-network-unary-union-running", targetSet.Name);
            var currentUnion = UnaryUnionOp.Union(currentNoded);
            var unionNoding = DiagnoseNodedSegments(currentUnion);
            var unionMs = phase.ElapsedMilliseconds;
            var dedupAndUnionTopologicallyEqual = explicitlyDeduplicated.Geometry.EqualsTopologically(currentUnion);
            var dissolvedTrial = Trial("current-network-nts-unary-union", currentUnion, unionNoding);
            await Save("current-network-dissolved", targetSet.Name);

            phase.Restart();
            activeDiagnostics = new { stage = "full-contour-noding-running", caseName = targetSet.Name,
                territoryCount = selected.Count };
            await Save("full-contour-noding-running", targetSet.Name);
            var contours = CreateSourceContourLinework(selected);
            var contourNoded = NodeLinework(contours);
            var contourNoding = DiagnoseNodedSegments(contourNoded);
            var contourNodingMs = phase.ElapsedMilliseconds;
            Console.WriteLine($"Source network targeted case {targetSet.Name}: full-contour noding={contourNodingMs}ms, ring components={contours.NumGeometries}, atomic segments={contourNoding.AtomicSegmentCount}, duplicate occurrences={contourNoding.DuplicateSegmentOccurrenceCount}.");
            activeDiagnostics = new { stage = "full-contour-unary-union-running", caseName = targetSet.Name,
                ringComponents = contours.NumGeometries, contourNodingMilliseconds = contourNodingMs, contourNoding };
            await Save("full-contour-unary-union-running", targetSet.Name);
            var contourUnion = UnaryUnionOp.Union(contourNoded);
            var contourUnionMs = phase.ElapsedMilliseconds - contourNodingMs;
            var contourUnionStats = DiagnoseNodedSegments(contourUnion);
            var contourTrial = Trial("full-source-contours-nts-unary-union", contourUnion, contourUnionStats,
                requireCompleteSourceAreaCoverage: true);
            await Save("full-source-contours-polygonized", targetSet.Name);

            var trials = new[] { currentTrial, deduplicatedTrial, dissolvedTrial, contourTrial };
            var trialReports = trials.Select(trial =>
            {
                var reconstruction = trial.Polygonization.Territories;
                var reconstructionOverlaps = BuildTerritoryOverlapDiagnostics(reconstruction);
                var territoryComparison = selected.Values.OrderBy(value => value.Code, StringComparer.Ordinal).Select(source =>
                {
                    reconstruction.TryGetValue(source.Code, out var output);
                    var sourceArea = SphericalAreaKm2(source.Geometry);
                    var rebuiltArea = output is null ? 0 : SphericalAreaKm2(output);
                    var intersectionArea = output is null ? 0 : SphericalAreaKm2(SafeIntersection(source.Geometry, output));
                    var gainedArea = output is null ? 0 : SphericalAreaKm2(SafeDifference(output, source.Geometry));
                    var lostArea = output is null ? sourceArea : SphericalAreaKm2(SafeDifference(source.Geometry, output));
                    return new
                    {
                        territory = source.Code,
                        wasMissingInWorldBaseline = priorMissing.Contains(source.Code),
                        sourceAreaKm2 = sourceArea,
                        reconstructedAreaKm2 = rebuiltArea,
                        intersectionAreaKm2 = intersectionArea,
                        gainedAreaKm2 = gainedArea,
                        lostAreaKm2 = lostArea,
                        topologicallyEqual = output?.EqualsTopologically(source.Geometry) ?? false,
                        sourceComponents = PolygonComponentCount(source.Geometry),
                        reconstructedComponents = output is null ? 0 : PolygonComponentCount(output),
                        sourceHoles = PolygonHoleCount(source.Geometry),
                        reconstructedHoles = output is null ? 0 : PolygonHoleCount(output),
                        valid = output?.IsValid ?? false
                    };
                }).ToArray();
                return (object)new
                {
                    method = trial.Name,
                    noding = trial.Noding,
                    polygonization = new
                    {
                        faceCount = trial.Polygonization.FaceCount,
                        assignedTerritories = trial.Polygonization.Territories.Count,
                        missingTerritories = trial.Polygonization.MissingTerritories,
                        invalidTerritories = trial.Polygonization.InvalidTerritories,
                        unassignedFaces = trial.Polygonization.UnassignedFaceCount,
                        excludedWaterFaces = trial.Polygonization.ExcludedWaterFaceCount,
                        multiSourceCoverageFaces = trial.Polygonization.MultiSourceFaceCount,
                        multiSourceCoverageAreaDegrees2 = trial.Polygonization.MultiSourceFaceAreaDegrees2,
                        partialSourceCoverageFaces = trial.Polygonization.PartialSourceCoverageFaceCount,
                        ambiguousSourceOwnershipFaces = trial.Polygonization.AmbiguousSourceOwnershipFaceCount,
                        ambiguousSourceOwnershipTerritories = trial.Polygonization.AmbiguousSourceOwnershipTerritories,
                        areaMembershipPrecisionFloorKm2 = AreaMembershipPrecisionFloorKm2,
                        areaMembershipPrecisionFloorPairCount = trial.Polygonization.AreaMembershipPrecisionFloorPairCount,
                        areaMembershipPrecisionFloorResidualKm2 = trial.Polygonization.AreaMembershipPrecisionFloorResidualKm2,
                        faceOwnershipAreasMeasured = trial.Polygonization.FaceOwnershipAreasMeasured,
                        faceOwnershipIssueCount = trial.Polygonization.FaceOwnershipIssueCount,
                        faceOwnershipIssueDetailsTruncated = trial.Polygonization.FaceOwnershipIssueCount > (trial.Polygonization.FaceOwnershipIssues?.Length ?? 0),
                        faceOwnershipIssues = (trial.Polygonization.FaceOwnershipIssues ?? Array.Empty<FaceOwnershipIssue>()).Select(issue => new
                        {
                            faceIndex = issue.FaceIndex,
                            kind = issue.Kind,
                            areaDegrees2 = issue.AreaDegrees2,
                            areaKm2 = issue.AreaKm2,
                            centroidLongitude = issue.CentroidLongitude,
                            centroidLatitude = issue.CentroidLatitude,
                            fullyCoveringTerritories = issue.FullyCoveringTerritories,
                            areaCoveredTerritories = issue.AreaCoveredTerritories,
                            positiveOverlapTerritories = issue.PositiveOverlapTerritories,
                            positiveOverlapAreasMeasured = issue.PositiveOverlapAreasMeasured,
                            positiveOverlaps = issue.PositiveOverlaps.Select(overlap => new
                            {
                                territory = overlap.Territory,
                                intersectionAreaDegrees2 = overlap.IntersectionAreaDegrees2,
                                fractionOfFace = overlap.FractionOfFace,
                                faceOutsideMaskAreaDegrees2 = overlap.FaceOutsideMaskAreaDegrees2,
                                faceOutsideMaskAreaKm2 = overlap.FaceOutsideMaskAreaKm2,
                                areaCoveredWithinArealThreshold = overlap.AreaCoveredWithinArealThreshold,
                                areaMembershipPrecisionFloorKm2 = overlap.AreaMembershipPrecisionFloorKm2,
                                differenceError = overlap.DifferenceError
                            }),
                            faceValid = issue.FaceValid,
                            faceValidityError = issue.FaceValidityError,
                            envelope = issue.Envelope,
                            coverageEvaluationErrors = issue.CoverageEvaluationErrors
                        }),
                        dangleCount = trial.Polygonization.DangleCount,
                        dangleLengthDegrees = trial.Polygonization.DangleLength,
                        cutEdgeCount = trial.Polygonization.CutEdgeCount,
                        cutEdgeLengthDegrees = trial.Polygonization.CutEdgeLength,
                        invalidRingCount = trial.Polygonization.InvalidRingCount,
                        invalidRingLengthDegrees = trial.Polygonization.InvalidRingLength,
                        faceExtractionMilliseconds = trial.Polygonization.FaceExtractionMilliseconds,
                        attributionMilliseconds = trial.Polygonization.AttributionMilliseconds,
                        outputValidationMilliseconds = trial.Polygonization.OutputValidationMilliseconds,
                        sourceAdjacencyCount = expectedAdjacencies.Count,
                        reconstructedAdjacencyCount = GetTerritoryAdjacencies(trial.Polygonization.Territories).Count,
                        changedAdjacencies = trial.ChangedAdjacencies,
                        territoryOverlapChanges = BuildTerritoryOverlapChangeDiagnostics(overlapPairs, reconstructionOverlaps),
                        polygonizationMilliseconds = trial.PolygonizationMilliseconds,
                        territories = territoryComparison
                    }
                };
            }).ToArray();

            results.Add(new
            {
                caseName = targetSet.Name,
                territoryCodes = selected.Keys.ToArray(),
                priorWorldMissingTerritoriesIncluded = selected.Keys.Where(priorMissing.Contains).ToArray(),
                source = new
                {
                    territoryCount = selected.Count,
                    sourceLandComponents = PolygonComponentCount(land),
                    sourceLandHoles = PolygonHoleCount(land),
                    summedMaskAreaKm2 = sourceAreaSum,
                    unionLandAreaKm2 = landArea,
                    pairwiseOverlapPairCount = overlapPairs.Length,
                    largestPairwiseOverlaps = overlapPairs.Take(20),
                    sourceAdjacencyCount = expectedAdjacencies.Count,
                    sourceAdjacencies = expectedAdjacencies.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                    currentLineworkComponents = currentLines.NumGeometries,
                    currentBorderComponents = borders.Sum(border => border.SourceLines.Length),
                    coastComponents = coast.Length
                },
                timings = new
                {
                    maskAndNetworkConstructionMilliseconds = constructionMs,
                    currentNetworkNodingMilliseconds = currentNodingMs,
                    currentNetworkUnaryUnionMilliseconds = unionMs,
                    fullContourNodingMilliseconds = contourNodingMs,
                    fullContourUnaryUnionMilliseconds = contourUnionMs,
                    caseElapsedMilliseconds = caseTimer.ElapsedMilliseconds
                },
                dedupAndDissolution = new
                {
                    explicitOutputComponents = explicitlyDeduplicated.Diagnostics.OutputComponentCount,
                    explicitOutputVertices = explicitlyDeduplicated.Diagnostics.OutputVertexCount,
                    ntsOutputComponents = currentUnion.NumGeometries,
                    explicitAndNtsTopologicallyEqual = dedupAndUnionTopologicallyEqual
                },
                trials = trialReports
            });
            Console.WriteLine($"Source network targeted case {targetSet.Name} complete: elapsed={caseTimer.Elapsed.TotalSeconds:F1}s; diagnostics checkpointed.");
            await Save("case-complete");
        }

        await Save("completed");
        Console.WriteLine($"Targeted source network experiments complete: cases={results.Count}, elapsed={totalTimer.Elapsed.TotalSeconds:F1}s, diagnostics saved to {path}.");
    }

    private static Geometry BuildUnmodifiedSharedBorderAndCoastLinework(IReadOnlyList<TerritoryBorder> borders,
        IReadOnlyList<LineString> coast)
    {
        var nodedCoast = NodeCoastlinesAtBorderEndpoints(coast, borders);
        var linework = new List<Geometry>(nodedCoast.Length + borders.Sum(border => border.SourceLines.Length));
        linework.AddRange(nodedCoast);
        linework.AddRange(borders.SelectMany(border => border.SourceLines).Select(line => (Geometry)line.Copy()));
        return Factory.CreateGeometryCollection(linework.ToArray());
    }

    private static object FindCellBoundariesNearTopologyConflict(IReadOnlyList<Cell> cells, string message)
    {
        Coordinate? conflict = null;
        var open = message.IndexOf('(');
        var close = open < 0 ? -1 : message.IndexOf(')', open + 1);
        if (open >= 0 && close > open)
        {
            var pair = message[(open + 1)..close].Split(',', 2);
            if (pair.Length == 2 &&
                double.TryParse(pair[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x) &&
                double.TryParse(pair[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y))
                conflict = new Coordinate(x, y);
        }
        if (conflict is null) return new { coordinate = (double[]?)null, nearestCellBoundaries = Array.Empty<object>() };

        const double searchRadiusDegrees = 0.01;
        var index = new STRtree<int>();
        for (var i = 0; i < cells.Count; i++) index.Insert(cells[i].Geometry.EnvelopeInternal, i);
        index.Build();
        var envelope = new Envelope(conflict);
        envelope.ExpandBy(searchRadiusDegrees);
        var point = Factory.CreatePoint(conflict);
        var nearest = index.Query(envelope).Select(i =>
        {
            var cell = cells[i];
            var nearestPoints = DistanceOp.NearestPoints(point, cell.Geometry.Boundary);
            var distance = nearestPoints.Length < 2 ? double.PositiveInfinity : nearestPoints[0].Distance(nearestPoints[1]);
            return new { cell = cell.Id, territory = cell.Territory, owner = cell.Owner,
                city = cell.Name, country = cell.Country, boundaryDistanceDegrees = distance };
        }).OrderBy(item => item.boundaryDistanceDegrees).Take(20).Cast<object>().ToArray();
        return new { coordinate = new[] { conflict.X, conflict.Y }, searchRadiusDegrees, nearestCellBoundaries = nearest };
    }

    private sealed record BorderEndpointGap(string Border, int ComponentIndex, double X, double Y,
        string? NearestNetworkComponent, bool? NearestIsCoast, double DistanceDegrees);

    private sealed record EndpointContactDiagnostics(object Summary, BorderEndpointGap[] Candidates);

    private static EndpointContactDiagnostics DiagnoseSourceBorderEndpointContacts(
        IReadOnlyList<TerritoryBorder> borders, IReadOnlyList<LineString> coast)
    {
        const double candidateRadiusDegrees = 0.01;
        var networkLines = borders.SelectMany(border => border.SourceLines.Select((line, componentIndex) =>
                (Border: border.Key, ComponentIndex: componentIndex, IsCoast: false, Line: line)))
            .Concat(coast.Select((line, index) => (Border: $"coast:{index}", ComponentIndex: 0, IsCoast: true, Line: line)))
            .ToArray();
        var index = new STRtree<int>();
        for (var i = 0; i < networkLines.Length; i++) index.Insert(networkLines[i].Line.EnvelopeInternal, i);
        index.Build();
        var distances = new List<BorderEndpointGap>();
        foreach (var border in borders)
        for (var componentIndex = 0; componentIndex < border.SourceLines.Length; componentIndex++)
        {
            var line = border.SourceLines[componentIndex];
            foreach (var endpoint in new[] { line.GetCoordinateN(0), line.GetCoordinateN(line.NumPoints - 1) })
            {
                var point = Factory.CreatePoint(endpoint);
                var envelope = new Envelope(endpoint);
                envelope.ExpandBy(candidateRadiusDegrees);
                var nearest = double.PositiveInfinity;
                var nearestIndex = -1;
                foreach (var candidateIndex in index.Query(envelope))
                {
                    if (networkLines[candidateIndex].Border == border.Key && networkLines[candidateIndex].ComponentIndex == componentIndex &&
                        !networkLines[candidateIndex].IsCoast) continue;
                    var distance = point.Distance(networkLines[candidateIndex].Line);
                    if (distance >= nearest) continue;
                    nearest = distance;
                    nearestIndex = candidateIndex;
                }
                var candidate = nearestIndex < 0 ? default : networkLines[nearestIndex];
                distances.Add(new BorderEndpointGap(border.Key, componentIndex, endpoint.X, endpoint.Y,
                    nearestIndex < 0 ? null : candidate.Border, nearestIndex < 0 ? null : candidate.IsCoast,
                    nearestIndex < 0 ? double.PositiveInfinity : nearest));
            }
        }
        var tolerance = 1e-12;
        var summary = new
        {
            endpointCount = distances.Count,
            exactOrCurrentTolerance = distances.Count(item => item.DistanceDegrees <= tolerance),
            greaterThanCurrentToleranceTo1eMinus9 = distances.Count(item => item.DistanceDegrees > tolerance && item.DistanceDegrees <= 1e-9),
            greaterThan1eMinus9To1eMinus7 = distances.Count(item => item.DistanceDegrees > 1e-9 && item.DistanceDegrees <= 1e-7),
            greaterThan1eMinus7To1eMinus5 = distances.Count(item => item.DistanceDegrees > 1e-7 && item.DistanceDegrees <= 1e-5),
            greaterThan1eMinus5To1eMinus3 = distances.Count(item => item.DistanceDegrees > 1e-5 && item.DistanceDegrees <= 1e-3),
            greaterThan1eMinus3ToCandidateRadius = distances.Count(item => item.DistanceDegrees > 1e-3 && item.DistanceDegrees <= candidateRadiusDegrees),
            nearestInSearchEnvelopeBeyondCandidateRadius = distances.Count(item => double.IsFinite(item.DistanceDegrees) && item.DistanceDegrees > candidateRadiusDegrees),
            nonFiniteNearestDistanceCount = distances.Count(item => !double.IsFinite(item.DistanceDegrees)),
            noOtherNetworkWithinCandidateRadius = distances.Count(item => !double.IsFinite(item.DistanceDegrees) || item.DistanceDegrees > candidateRadiusDegrees),
            currentCoastContactToleranceDegrees = tolerance,
            candidateSearchRadiusDegrees = candidateRadiusDegrees
        };
        var candidates = distances.Where(item => item.DistanceDegrees > tolerance && item.DistanceDegrees <= candidateRadiusDegrees)
            .OrderBy(item => item.DistanceDegrees).Take(100).ToArray();
        return new EndpointContactDiagnostics(summary, candidates);
    }

    private static object ToLineDiagnostic(Geometry line) => new
    {
        lengthDegrees = line.Length,
        coordinates = line.Coordinates.Select(point => new[] { point.X, point.Y }).ToArray()
    };

    private static List<TerritoryBorder> BuildTerritoryBorders(IReadOnlyDictionary<string, TerritorySource> territories)
    {
        var values = territories.Values.OrderBy(value => value.Code, StringComparer.Ordinal).ToArray();
        var borders = new List<TerritoryBorder>();
        for (var i = 0; i < values.Length; i++)
        for (var j = i + 1; j < values.Length; j++)
        {
            var a = values[i];
            var b = values[j];
            if (!a.Geometry.EnvelopeInternal.Intersects(b.Geometry.EnvelopeInternal)) continue;
            Geometry shared;
            try { shared = a.Geometry.Boundary.Intersection(b.Geometry.Boundary); }
            catch { continue; }
            var pieces = EnumerateLines(shared)
                .Where(line => !line.IsEmpty && line.NumPoints >= 2 && line.Length > 1e-10)
                .SelectMany(SplitAtAntimeridian)
                .Where(line => line.NumPoints >= 2)
                .ToArray();
            var merger = new LineMerger();
            foreach (var piece in pieces) merger.Add(piece);
            var merged = merger.GetMergedLineStrings().Cast<LineString>()
                .Where(line => !line.IsEmpty && line.NumPoints >= 2 && line.Length > 1e-10)
                .OrderBy(line => line.EnvelopeInternal.MinX)
                .ThenBy(line => line.EnvelopeInternal.MinY)
                .ThenByDescending(line => line.Length)
                .ToArray();
            var lines = merged.Length == 0 && pieces.Length > 0 ? pieces : merged;
            if (lines.Length == 0) continue;
            borders.Add(new TerritoryBorder(TerritoryPairKey(a.Code, b.Code), a.Code, b.Code,
                a.Owner, b.Owner, lines));
        }
        return borders;
    }

    private static PolygonizationResult BuildTerritoriesForMethod(string method,
        IReadOnlyList<TerritoryBorder> borders,
        IReadOnlyDictionary<string, LineString[]> linesByBorder,
        IReadOnlySet<string> restoredBorders,
        IReadOnlyList<LineString> coast,
        IReadOnlyDictionary<string, TerritorySource> source,
        bool allowFullUnionNodingFallback = false)
    {
        var nodedCoast = NodeCoastlinesAtBorderEndpoints(coast, borders);
        var linework = new List<Geometry>(nodedCoast.Length + borders.Count * 2);
        linework.AddRange(nodedCoast);
        foreach (var border in borders)
        {
            var lines = restoredBorders.Contains(border.Key)
                ? border.SourceLines
                : linesByBorder.TryGetValue(border.Key, out var provided) ? provided : border.SourceLines;
            foreach (var line in lines)
            {
                var simplified = restoredBorders.Contains(border.Key) ? (LineString)line.Copy() : Simplify(line, method);
                if (simplified.NumPoints >= 2 && simplified.Length > 1e-10) linework.Add(simplified);
            }
        }

        PolygonizationResult? direct = null;
        try
        {
            Console.WriteLine($"Global reconstruction {method}: polygonizing {linework.Count:N0} shared/coast line components after indexed robust noding.");
            direct = PolygonizeTerritoryLinework(Factory.CreateGeometryCollection(linework.ToArray()), source, false);

            if (direct is not null && direct.MissingTerritoryCount == 0 && direct.InvalidTerritoryCount == 0 &&
                direct.UnassignedFaceCount == 0 && direct.Territories.Count == source.Count)
            {
                var expectedAdjacencies = borders.Select(border => border.Key).ToHashSet(StringComparer.Ordinal);
                var directAdjacencies = GetTerritoryAdjacencies(direct.Territories);
                var adjacencyChanges = ChangedTerritoryAdjacencies(expectedAdjacencies, directAdjacencies);
                if (adjacencyChanges.Length == 0)
                {
                    Console.WriteLine($"Global reconstruction {method}: indexed-noded polygonization accepted; all {expectedAdjacencies.Count} territorial adjacencies preserved.");
                    return direct;
                }
                Console.WriteLine($"Global reconstruction {method}: indexed-noded result faces={direct.FaceCount}, adjacency changes={adjacencyChanges.Length}.");
            }
            else if (direct is not null)
                Console.WriteLine($"Global reconstruction {method}: indexed-noded result faces={direct.FaceCount}, territories={direct.Territories.Count}/{source.Count}, missing={direct.MissingTerritoryCount}, invalid={direct.InvalidTerritoryCount}, unassigned={direct.UnassignedFaceCount}.");
        }
        catch (Exception error)
        {
            Console.WriteLine($"Global reconstruction {method}: indexed-noded polygonization raised {error.GetType().Name}: {error.Message}");
        }

        if (!allowFullUnionNodingFallback)
        {
            if (direct is not null)
                Console.WriteLine($"Global reconstruction {method}: returning the measured indexed-noded result for local contour recovery; full-union noding is disabled for this pass.");
            return direct ?? new PolygonizationResult(new Dictionary<string, Geometry>(StringComparer.Ordinal),
                0, 0, 0, source.Keys.OrderBy(code => code, StringComparer.Ordinal).ToArray(), Array.Empty<string>());
        }

        Console.WriteLine($"Global reconstruction {method}: applying full-union noding to {linework.Count:N0} line components after local contour recovery.");
        Geometry noded;
        try { noded = UnaryUnionOp.Union(linework); }
        catch
        {
            noded = UnaryUnionOp.Union(linework.Select(line => line.Buffer(0)));
        }
        return PolygonizeTerritoryLinework(noded, source, true);
    }

    private static LineString[] NodeCoastlinesAtBorderEndpoints(IReadOnlyList<LineString> coast,
        IReadOnlyList<TerritoryBorder> borders)
    {
        if (coast.Count == 0 || borders.Count == 0) return coast.Select(line => (LineString)line.Copy()).ToArray();
        const double exactContactToleranceDegrees = 1e-12;
        var index = new STRtree<int>();
        for (var i = 0; i < coast.Count; i++) index.Insert(coast[i].EnvelopeInternal, i);
        index.Build();
        var inserts = coast.Select(_ => new Dictionary<int, List<(double T, Coordinate Point)>>()).ToArray();
        var nodeKeys = coast.Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string CoordinateKey(Coordinate coordinate) =>
            $"{Math.Round(coordinate.X, 12):F12}|{Math.Round(coordinate.Y, 12):F12}";

        foreach (var border in borders)
        foreach (var line in border.SourceLines)
        foreach (var endpoint in new[] { line.GetCoordinateN(0), line.GetCoordinateN(line.NumPoints - 1) })
        {
            if (!seen.Add(CoordinateKey(endpoint))) continue;
            var point = Factory.CreatePoint(endpoint);
            var envelope = new Envelope(endpoint);
            envelope.ExpandBy(exactContactToleranceDegrees);
            foreach (var coastIndex in index.Query(envelope))
            {
                var coastline = coast[coastIndex];
                var nearest = DistanceOp.NearestPoints(point, coastline);
                if (nearest.Length < 2 || nearest[0].Distance(nearest[1]) > exactContactToleranceDegrees) continue;
                var coordinates = coastline.Coordinates;
                nodeKeys[coastIndex].Add(CoordinateKey(endpoint));
                if (coordinates.Any(coordinate => coordinate.Distance(endpoint) <= exactContactToleranceDegrees)) continue;

                var bestDistance = double.PositiveInfinity;
                var bestSegment = -1;
                var bestT = 0.0;
                for (var segment = 0; segment < coordinates.Length - 1; segment++)
                {
                    var a = coordinates[segment];
                    var b = coordinates[segment + 1];
                    var dx = b.X - a.X;
                    var dy = b.Y - a.Y;
                    var lengthSquared = dx * dx + dy * dy;
                    if (lengthSquared <= 1e-24) continue;
                    var t = Math.Clamp(((endpoint.X - a.X) * dx + (endpoint.Y - a.Y) * dy) / lengthSquared, 0.0, 1.0);
                    var x = a.X + t * dx;
                    var y = a.Y + t * dy;
                    var distance = Math.Sqrt((endpoint.X - x) * (endpoint.X - x) + (endpoint.Y - y) * (endpoint.Y - y));
                    if (distance >= bestDistance) continue;
                    bestDistance = distance;
                    bestSegment = segment;
                    bestT = t;
                }
                if (bestSegment < 0 || bestT <= 1e-12 || bestT >= 1.0 - 1e-12 || bestDistance > exactContactToleranceDegrees) continue;
                if (!inserts[coastIndex].TryGetValue(bestSegment, out var points))
                    inserts[coastIndex][bestSegment] = points = new List<(double T, Coordinate Point)>();
                if (!points.Any(item => item.Point.Distance(endpoint) <= exactContactToleranceDegrees))
                    points.Add((bestT, new Coordinate(endpoint)));
            }
        }

        var output = new List<LineString>(coast.Count + seen.Count);
        for (var lineIndex = 0; lineIndex < coast.Count; lineIndex++)
        {
            var line = coast[lineIndex];
            if (inserts[lineIndex].Count == 0 && nodeKeys[lineIndex].Count == 0)
            {
                output.Add((LineString)line.Copy());
                continue;
            }
            var coordinates = line.Coordinates;
            var rebuilt = new List<Coordinate>(coordinates.Length + inserts[lineIndex].Values.Sum(points => points.Count));
            for (var segment = 0; segment < coordinates.Length - 1; segment++)
            {
                rebuilt.Add(new Coordinate(coordinates[segment]));
                if (!inserts[lineIndex].TryGetValue(segment, out var points)) continue;
                rebuilt.AddRange(points.OrderBy(item => item.T).Select(item => item.Point));
            }
            rebuilt.Add(new Coordinate(coordinates[^1]));

            var chunkStart = 0;
            for (var coordinateIndex = 1; coordinateIndex < rebuilt.Count; coordinateIndex++)
            {
                if (!nodeKeys[lineIndex].Contains(CoordinateKey(rebuilt[coordinateIndex]))) continue;
                if (coordinateIndex > chunkStart)
                    output.Add(Factory.CreateLineString(rebuilt.Skip(chunkStart).Take(coordinateIndex - chunkStart + 1).ToArray()));
                chunkStart = coordinateIndex;
            }
            if (chunkStart < rebuilt.Count - 1)
                output.Add(Factory.CreateLineString(rebuilt.Skip(chunkStart).ToArray()));
        }
        return output.ToArray();
    }

    private static PolygonizationResult PolygonizeTerritoryLinework(Geometry linework,
        IReadOnlyDictionary<string, TerritorySource> source,
        bool fullUnionNodingFallback, bool requireCompleteSourceAreaCoverage = false)
    {
        var timer = Stopwatch.StartNew();
        Console.WriteLine($"Network polygonization: robust noding started; input components={linework.NumGeometries}.");
        var noded = NodeLinework(linework);
        Console.WriteLine($"Network polygonization: robust noding completed; output components={noded.NumGeometries}, elapsed={timer.ElapsedMilliseconds}ms.");
        return PolygonizeNodedTerritoryLinework(noded, source, fullUnionNodingFallback, requireCompleteSourceAreaCoverage);
    }

    private static PolygonizationResult PolygonizeNodedTerritoryLinework(Geometry nodedLinework,
        IReadOnlyDictionary<string, TerritorySource> source,
        bool fullUnionNodingFallback, bool requireCompleteSourceAreaCoverage = false)
    {
        var faceTimer = Stopwatch.StartNew();
        Console.WriteLine($"Network polygonization: face extraction started; masks={source.Count}, noded line components={nodedLinework.NumGeometries}.");
        var polygonizer = new Polygonizer();
        polygonizer.Add(nodedLinework);
        var dangles = polygonizer.GetDangles().Cast<Geometry>().ToArray();
        var cutEdges = polygonizer.GetCutEdges().Cast<Geometry>().ToArray();
        var invalidRings = polygonizer.GetInvalidRingLines().Cast<Geometry>().ToArray();
        var faces = polygonizer.GetPolygons().Cast<Geometry>()
            .Where(face => !face.IsEmpty && face.Area > 1e-14)
            .ToArray();
        var faceExtractionMilliseconds = faceTimer.ElapsedMilliseconds;
        Console.WriteLine($"Network polygonization: face extraction completed; faces={faces.Length}, dangles={dangles.Length}, cut edges={cutEdges.Length}, invalid rings={invalidRings.Length}, elapsed={faceExtractionMilliseconds}ms.");
        var attributionTimer = Stopwatch.StartNew();
        var territoryIndex = new STRtree<string>();
        var preparedTerritories = new Dictionary<string, NetTopologySuite.Geometries.Prepared.IPreparedGeometry>(StringComparer.Ordinal);
        foreach (var item in source.Values)
        {
            territoryIndex.Insert(item.Geometry.EnvelopeInternal, item.Code);
            preparedTerritories[item.Code] = NetTopologySuite.Geometries.Prepared.PreparedGeometryFactory.Prepare(item.Geometry);
        }
        territoryIndex.Build();
        Console.WriteLine($"Network polygonization: face attribution index ready; masks={preparedTerritories.Count}, elapsed={attributionTimer.ElapsedMilliseconds}ms.");
        var assigned = source.Keys.ToDictionary(key => key, _ => new List<Geometry>(), StringComparer.Ordinal);
        var unassigned = 0;
        var excludedWater = 0;
        var multiSourceFaceCount = 0;
        var multiSourceFaceArea = 0.0;
        var partialSourceCoverageFaceCount = 0;
        var ambiguousSourceOwnershipFaceCount = 0;
        var areaMembershipPrecisionFloorPairCount = 0;
        var areaMembershipPrecisionFloorResidualKm2 = 0.0;
        var ambiguousSourceOwnershipTerritories = new HashSet<string>(StringComparer.Ordinal);
        var faceOwnershipIssues = new List<FaceOwnershipIssue>();
        long envelopeCandidateCount = 0;
        long preparedIntersectionCount = 0;
        long exactIntersectionOverlayCount = 0;
        long differenceOverlayCount = 0;
        for (var faceIndex = 0; faceIndex < faces.Length; faceIndex++)
        {
            if (faceIndex > 0 && faceIndex % 250 == 0)
                Console.WriteLine($"Network polygonization: attributing face {faceIndex}/{faces.Length}; elapsed={attributionTimer.ElapsedMilliseconds}ms, envelope candidates={envelopeCandidateCount}, prepared intersections={preparedIntersectionCount}, exact intersection overlays={exactIntersectionOverlayCount}, difference overlays={differenceOverlayCount}.");
            var face = faces[faceIndex];
            var faceMaskCandidates = territoryIndex.Query(face.EnvelopeInternal).Distinct(StringComparer.Ordinal).ToArray();
            envelopeCandidateCount += faceMaskCandidates.Length;
            if (!requireCompleteSourceAreaCoverage)
            {
                var fastPositiveCodes = new List<string>();
                var fastFullyCoveredCodes = new List<string>();
                var fastCoverageErrors = new List<string>();
                foreach (var code in faceMaskCandidates)
                {
                    var preparedMask = preparedTerritories[code];
                    try
                    {
                        if (preparedMask.Covers(face))
                        {
                            fastPositiveCodes.Add(code);
                            fastFullyCoveredCodes.Add(code);
                        }
                        else if (preparedMask.Overlaps(face) || preparedMask.Within(face))
                        {
                            fastPositiveCodes.Add(code);
                        }
                    }
                    catch (Exception error)
                    {
                        fastCoverageErrors.Add($"{code}.prepared-area-predicate: {error.GetType().Name}: {error.Message}");
                    }
                }
                preparedIntersectionCount += fastPositiveCodes.Count;
                if (fastPositiveCodes.Count > 1)
                {
                    multiSourceFaceCount++;
                    multiSourceFaceArea += face.Area;
                }
                var fastPartialCoverage = fastPositiveCodes.Count > fastFullyCoveredCodes.Count;
                if (fastPartialCoverage) partialSourceCoverageFaceCount++;
                if (fastPositiveCodes.Count > 1 || fastPartialCoverage || fastFullyCoveredCodes.Count > 1 || fastCoverageErrors.Count > 0)
                {
                    var fastKinds = new List<string>();
                    if (fastPositiveCodes.Count > 1) fastKinds.Add("multiple-source-overlap");
                    if (fastPartialCoverage) fastKinds.Add("partial-source-coverage");
                    if (fastFullyCoveredCodes.Count > 1) fastKinds.Add("multiple-full-source-coverage");
                    if (fastCoverageErrors.Count > 0) fastKinds.Add("source-coverage-evaluation-failed");
                    var centroid = face.Centroid.Coordinate;
                    var validation = new IsValidOp(face).ValidationError;
                    var envelope = face.EnvelopeInternal;
                    faceOwnershipIssues.Add(new FaceOwnershipIssue(faceIndex, string.Join("+", fastKinds), face.Area,
                        SphericalAreaKm2(face), centroid.X, centroid.Y,
                        fastFullyCoveredCodes.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
                        fastFullyCoveredCodes.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
                        fastPositiveCodes.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
                        Array.Empty<FaceSourceOverlap>(), face.IsValid, validation?.Message,
                        new[] { envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY },
                        fastCoverageErrors.Take(10).ToArray(), PositiveOverlapAreasMeasured: false));
                }

                var fastPoint = face.InteriorPoint;
                var fastPointOwners = territoryIndex.Query(fastPoint.EnvelopeInternal)
                    .Where(code => preparedTerritories[code].Covers(fastPoint))
                    .ToArray();
                if (fastPointOwners.Length == 0)
                {
                    var bestCode = "";
                    var bestOverlap = 0.0;
                    foreach (var code in fastPositiveCodes.OrderBy(code => code, StringComparer.Ordinal))
                    {
                        try
                        {
                            exactIntersectionOverlayCount++;
                            var overlap = face.Intersection(source[code].Geometry).Area;
                            if (overlap > bestOverlap) { bestOverlap = overlap; bestCode = code; }
                        }
                        catch { }
                    }
                    if (bestCode.Length == 0)
                    {
                        if (bestOverlap > 1e-14) unassigned++;
                        else excludedWater++;
                        continue;
                    }
                    assigned[bestCode].Add(face);
                    continue;
                }
                if (fastPointOwners.Length > 1) exactIntersectionOverlayCount += fastPointOwners.Length;
                var fastTarget = fastPointOwners.Length == 1 ? fastPointOwners[0] : fastPointOwners
                    .OrderByDescending(code => FaceOverlapArea(face, source[code].Geometry))
                    .ThenBy(code => code, StringComparer.Ordinal)
                    .First();
                assigned[fastTarget].Add(face);
                continue;
            }
            var positiveSourceOverlapCodes = new List<string>();
            var positiveSourceOverlaps = new List<FaceSourceOverlap>();
            var coverageEvaluationErrors = new List<string>();
            var coverageFailureSourceCodes = new HashSet<string>(StringComparer.Ordinal);
            var fullyCoveredSourceCodes = new List<string>();
            var areaCoveredSourceCodes = new List<string>();
            var fullyCoveredByAnySource = false;
            foreach (var code in faceMaskCandidates)
            {
                var mask = source[code].Geometry;
                var coversFace = false;
                var intersectsFace = false;
                try
                {
                    var preparedMask = preparedTerritories[code];
                    coversFace = preparedMask.Covers(face);
                    if (coversFace)
                    {
                        fullyCoveredByAnySource = true;
                        fullyCoveredSourceCodes.Add(code);
                        areaCoveredSourceCodes.Add(code);
                    }
                    else
                    {
                        intersectsFace = preparedMask.Intersects(face);
                        if (intersectsFace) preparedIntersectionCount++;
                    }
                }
                catch (Exception error)
                {
                    coverageFailureSourceCodes.Add(code);
                    coverageEvaluationErrors.Add($"{code}.prepared-coverage: {error.GetType().Name}: {error.Message}");
                }
                if (!coversFace && !intersectsFace) continue;
                try
                {
                    var overlapArea = coversFace ? face.Area : face.Intersection(mask).Area;
                    if (!coversFace) exactIntersectionOverlayCount++;
                    if (overlapArea > 1e-14)
                    {
                        positiveSourceOverlapCodes.Add(code);
                        var outsideArea = 0.0;
                        var outsideAreaKm2 = 0.0;
                        var areaCoveredWithinArealThreshold = coversFace;
                        string? differenceError = null;
                        if (!coversFace)
                        {
                            try
                            {
                                differenceOverlayCount++;
                                var outside = face.Difference(mask);
                                outsideArea = outside.Area;
                                outsideAreaKm2 = SphericalAreaKm2(outside);
                                areaCoveredWithinArealThreshold = outsideAreaKm2 <= AreaMembershipPrecisionFloorKm2;
                                if (areaCoveredWithinArealThreshold)
                                {
                                    areaCoveredSourceCodes.Add(code);
                                    areaMembershipPrecisionFloorPairCount++;
                                    areaMembershipPrecisionFloorResidualKm2 += outsideAreaKm2;
                                }
                            }
                            catch (Exception error)
                            {
                                differenceError = $"{code}.difference: {error.GetType().Name}: {error.Message}";
                                coverageFailureSourceCodes.Add(code);
                                coverageEvaluationErrors.Add(differenceError);
                            }
                        }
                        positiveSourceOverlaps.Add(new FaceSourceOverlap(code, overlapArea, overlapArea / face.Area,
                            outsideArea, outsideAreaKm2, areaCoveredWithinArealThreshold,
                            AreaMembershipPrecisionFloorKm2, differenceError));
                    }
                }
                catch (Exception error)
                {
                    coverageFailureSourceCodes.Add(code);
                    coverageEvaluationErrors.Add($"{code}.intersection: {error.GetType().Name}: {error.Message}");
                }
            }
            if (positiveSourceOverlapCodes.Count > 1)
            {
                multiSourceFaceCount++;
                multiSourceFaceArea += face.Area;
            }
            var hasPartialCoverage = positiveSourceOverlapCodes.Count > areaCoveredSourceCodes.Count;
            if (hasPartialCoverage) partialSourceCoverageFaceCount++;

            var hasMultiplePositiveOverlaps = positiveSourceOverlapCodes.Count > 1;
            var hasCoveragePredicateOnlyFailure = !fullyCoveredByAnySource && areaCoveredSourceCodes.Count > 0;
            if (hasMultiplePositiveOverlaps || hasPartialCoverage || fullyCoveredSourceCodes.Count > 1 ||
                coverageEvaluationErrors.Count > 0 || hasCoveragePredicateOnlyFailure)
            {
                var kinds = new List<string>();
                if (hasMultiplePositiveOverlaps) kinds.Add("multiple-source-overlap");
                if (hasPartialCoverage) kinds.Add("partial-source-coverage");
                if (fullyCoveredSourceCodes.Count > 1) kinds.Add("multiple-full-source-coverage");
                if (coverageEvaluationErrors.Count > 0) kinds.Add("source-coverage-evaluation-failed");
                if (hasCoveragePredicateOnlyFailure) kinds.Add("covers-predicate-false-within-1e-6-km2");
                var centroid = face.Centroid.Coordinate;
                var validation = new IsValidOp(face).ValidationError;
                var envelope = face.EnvelopeInternal;
                faceOwnershipIssues.Add(new FaceOwnershipIssue(faceIndex, string.Join("+", kinds), face.Area,
                    SphericalAreaKm2(face), centroid.X, centroid.Y,
                    fullyCoveredSourceCodes.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
                    areaCoveredSourceCodes.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
                    positiveSourceOverlapCodes.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
                    positiveSourceOverlaps.OrderByDescending(overlap => overlap.FractionOfFace).ToArray(),
                    face.IsValid, validation?.Message,
                    new[] { envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY },
                    coverageEvaluationErrors.Take(10).ToArray()));
            }

            if (requireCompleteSourceAreaCoverage)
            {
                var intersectionOrDifferenceFailed = coverageEvaluationErrors.Any(error =>
                    error.Contains(".intersection:", StringComparison.Ordinal) || error.Contains(".difference:", StringComparison.Ordinal));
                var positiveOverlapSet = positiveSourceOverlapCodes.ToHashSet(StringComparer.Ordinal);
                var completeAreaOwnership = positiveOverlapSet.Count > 0 && areaCoveredSourceCodes.Count == positiveOverlapSet.Count &&
                    areaCoveredSourceCodes.All(positiveOverlapSet.Contains) && positiveOverlapSet.All(areaCoveredSourceCodes.Contains);
                if (!intersectionOrDifferenceFailed && completeAreaOwnership)
                {
                    // Preserve existing positive-area source overlaps by assigning a face to every
                    // source mask that covers its full area. This does not resolve or invent ownership.
                    foreach (var code in areaCoveredSourceCodes) assigned[code].Add(face);
                    continue;
                }
                if (positiveSourceOverlapCodes.Count > 0 || coverageEvaluationErrors.Count > 0)
                {
                    ambiguousSourceOwnershipFaceCount++;
                    foreach (var code in positiveSourceOverlapCodes) ambiguousSourceOwnershipTerritories.Add(code);
                    foreach (var code in coverageFailureSourceCodes) ambiguousSourceOwnershipTerritories.Add(code);
                    unassigned++;
                    continue;
                }
                excludedWater++;
                continue;
            }

            var point = face.InteriorPoint;
            var candidates = territoryIndex.Query(point.EnvelopeInternal)
                .Where(code => preparedTerritories[code].Covers(point))
                .ToArray();
            if (candidates.Length == 0)
            {
                // Simplified borders may move a face point across its original border. Use
                // the face's largest source overlap, with stable code ordering as a tie-break.
                candidates = territoryIndex.Query(face.EnvelopeInternal).ToArray();
                var bestCode = "";
                var bestOverlap = 0.0;
                foreach (var code in candidates.OrderBy(code => code, StringComparer.Ordinal))
                {
                    try
                    {
                        var overlap = face.Intersection(source[code].Geometry).Area;
                        if (overlap > bestOverlap) { bestOverlap = overlap; bestCode = code; }
                    }
                    catch { }
                }
                if (bestCode.Length == 0)
                {
                    if (bestOverlap > 1e-14) unassigned++;
                    else excludedWater++;
                    continue;
                }
                assigned[bestCode].Add(face);
                continue;
            }

            var target = candidates.Length == 1 ? candidates[0] : candidates
                .OrderByDescending(code => FaceOverlapArea(face, source[code].Geometry))
                .ThenBy(code => code, StringComparer.Ordinal)
                .First();
            assigned[target].Add(face);
        }
        var attributionMilliseconds = attributionTimer.ElapsedMilliseconds;
        Console.WriteLine($"Network polygonization: face attribution completed; multi-source={multiSourceFaceCount}, partial coverage={partialSourceCoverageFaceCount}, unassigned={unassigned}, elapsed={attributionMilliseconds}ms.");

        var validationTimer = Stopwatch.StartNew();
        var output = new Dictionary<string, Geometry>(StringComparer.Ordinal);
        var territoryIndexForLog = 0;
        foreach (var territory in source.Values)
        {
            territoryIndexForLog++;
            var parts = assigned[territory.Code];
            if (parts.Count == 0) continue;
            Geometry merged;
            try { merged = UnaryUnionOp.Union(parts); }
            catch { merged = UnaryUnionOp.Union(parts.Select(part => part.Buffer(0))); }
            if (!merged.IsValid) merged = merged.Buffer(0);
            output[territory.Code] = merged;
            if (territoryIndexForLog % 25 == 0)
                Console.WriteLine($"Network polygonization: merged {territoryIndexForLog}/{source.Count} territories; elapsed={validationTimer.ElapsedMilliseconds}ms.");
        }
        var missing = source.Keys.Where(code => !output.ContainsKey(code)).OrderBy(code => code, StringComparer.Ordinal).ToArray();
        var invalid = output.Where(item => !item.Value.IsValid).Select(item => item.Key)
            .OrderBy(code => code, StringComparer.Ordinal).ToArray();
        var outputValidationMilliseconds = validationTimer.ElapsedMilliseconds;
        Console.WriteLine($"Network polygonization: output validation completed; reconstructed={output.Count}/{source.Count}, invalid={invalid.Length}, missing={missing.Length}, elapsed={outputValidationMilliseconds}ms.");
        return new PolygonizationResult(output, faces.Length, unassigned, excludedWater, missing, invalid,
            fullUnionNodingFallback, dangles.Length, dangles.Sum(line => line.Length),
            cutEdges.Length, cutEdges.Sum(line => line.Length), invalidRings.Length,
            invalidRings.Sum(line => line.Length),
            dangles.OrderByDescending(line => line.Length).Take(100).ToArray(),
            cutEdges.OrderByDescending(line => line.Length).Take(100).ToArray(),
            invalidRings.OrderByDescending(line => line.Length).Take(100).ToArray(),
            multiSourceFaceCount, multiSourceFaceArea, partialSourceCoverageFaceCount,
            faceExtractionMilliseconds, attributionMilliseconds, outputValidationMilliseconds,
            ambiguousSourceOwnershipFaceCount, ambiguousSourceOwnershipTerritories.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
            faceOwnershipIssues.OrderByDescending(issue => issue.AreaKm2).ThenBy(issue => issue.FaceIndex).Take(100).ToArray(),
            faceOwnershipIssues.Count, areaMembershipPrecisionFloorPairCount, areaMembershipPrecisionFloorResidualKm2,
            FaceOwnershipAreasMeasured: requireCompleteSourceAreaCoverage);
    }

    private static string[] BuildTopologyValidationFailureReasons(bool globalSourceFallback,
        int sourceCellGeometryFallbackCount, int rebuiltCellCount, int sourceCellCount, int emptyCellCount, int invalidCellCount,
        int sourceTerritoryCount, PolygonizationResult build,
        int lostCellAdjacencyCount, int createdCellAdjacencyCount,
        IReadOnlyCollection<string> territoryAdjacencyChanges, int territoryOverlapPairCount,
        double cellCoverageGapKm2, double cellOverlapKm2, double coastlineDifferenceKm,
        int lostCoveredSeedCount)
    {
        var reasons = new List<string>();
        if (globalSourceFallback) reasons.Add("canonical source territory contours were restored; the selected border simplification was not applied world-wide");
        if (sourceCellGeometryFallbackCount > 0) reasons.Add($"{sourceCellGeometryFallbackCount} cell geometry(ies) fell back to the published source geometry");
        if (rebuiltCellCount != sourceCellCount) reasons.Add($"cell count changed from {sourceCellCount} to {rebuiltCellCount}");
        if (emptyCellCount > 0) reasons.Add($"{emptyCellCount} empty cell(s)");
        if (invalidCellCount > 0) reasons.Add($"{invalidCellCount} invalid cell(s)");
        if (build.Territories.Count != sourceTerritoryCount)
            reasons.Add($"territory count changed from {sourceTerritoryCount} to {build.Territories.Count}");
        if (build.MissingTerritoryCount > 0)
            reasons.Add($"{build.MissingTerritoryCount} territory polygon(s) missing");
        if (build.InvalidTerritoryCount > 0) reasons.Add($"{build.InvalidTerritoryCount} invalid territory polygon(s)");
        if (build.UnassignedFaceCount > 0) reasons.Add($"{build.UnassignedFaceCount} polygon face(s) unassigned");
        if (lostCellAdjacencyCount > 0) reasons.Add($"{lostCellAdjacencyCount} cell adjacency(ies) lost");
        if (createdCellAdjacencyCount > 0) reasons.Add($"{createdCellAdjacencyCount} cell adjacency(ies) created");
        if (territoryAdjacencyChanges.Count > 0) reasons.Add($"{territoryAdjacencyChanges.Count} territory adjacency(ies) changed");
        if (territoryOverlapPairCount > 0) reasons.Add($"{territoryOverlapPairCount} territory overlap pair(s)");
        if (cellCoverageGapKm2 > 1e-4) reasons.Add($"cell coverage gaps total {cellCoverageGapKm2:F6} km²");
        if (cellOverlapKm2 > 1e-4) reasons.Add($"cell overlaps total {cellOverlapKm2:F6} km²");
        if (coastlineDifferenceKm > 0.01) reasons.Add($"coastline symmetric difference {coastlineDifferenceKm:F3} km");
        if (lostCoveredSeedCount > 0) reasons.Add($"{lostCoveredSeedCount} previously covered city seed(s) became uncovered");
        return reasons.ToArray();
    }

    private static Geometry NodeLinework(Geometry linework)
    {
        var strings = EnumerateLines(linework)
            .Where(line => !line.IsEmpty && line.NumPoints >= 2)
            .Select(line => (ISegmentString)new NodedSegmentString(
                line.Coordinates.Select(point => new Coordinate(point)).ToArray(), null!))
            .ToList();
        if (strings.Count == 0) return Factory.CreateMultiLineString(Array.Empty<LineString>());

        var intersector = new IntersectionAdder(new RobustLineIntersector());
        var noder = new MCIndexNoder(intersector);
        noder.ComputeNodes(strings);
        var substrings = NodedSegmentString.GetNodedSubstrings(strings);
        var result = substrings
            .Select(item => Factory.CreateLineString(item.Coordinates.Select(point => new Coordinate(point)).ToArray()))
            .Where(line => !line.IsEmpty && line.NumPoints >= 2 && line.Length > 1e-14)
            .ToArray();
        return Factory.CreateMultiLineString(result);
    }

    private static CanonicalNodedNetwork DeduplicateNodedSegments(Geometry nodedLinework)
    {
        var occurrences = new Dictionary<string, (Coordinate A, Coordinate B, int Count)>(StringComparer.Ordinal);
        foreach (var line in EnumerateLines(nodedLinework))
        for (var i = 0; i < line.NumPoints - 1; i++)
        {
            var first = line.GetCoordinateN(i);
            var second = line.GetCoordinateN(i + 1);
            if (first.Equals2D(second)) continue;
            var forward = CompareCoordinates(first, second) <= 0;
            var a = forward ? first : second;
            var b = forward ? second : first;
            var key = CoordinateBitsKey(a) + ":" + CoordinateBitsKey(b);
            if (occurrences.TryGetValue(key, out var item))
                occurrences[key] = (item.A, item.B, item.Count + 1);
            else
                occurrences[key] = (new Coordinate(a), new Coordinate(b), 1);
        }

        var segments = occurrences.Values
            .OrderBy(item => item.A.X).ThenBy(item => item.A.Y)
            .ThenBy(item => item.B.X).ThenBy(item => item.B.Y)
            .Select(item => Factory.CreateLineString(new[] { item.A, item.B }))
            .ToArray();
        var merger = new LineMerger();
        foreach (var segment in segments) merger.Add(segment);
        var mergedLines = merger.GetMergedLineStrings().Cast<LineString>().ToArray();
        var diagnostics = new NodedSegmentDiagnostics(
            occurrences.Values.Sum(item => item.Count), occurrences.Count,
            occurrences.Values.Sum(item => item.Count - 1), occurrences.Values.Count(item => item.Count > 1),
            mergedLines.Length, mergedLines.Sum(line => line.NumPoints),
            nodedLinework.IsValid,
            mergedLines.Length == 0 || Factory.CreateMultiLineString(mergedLines).IsValid);
        return new CanonicalNodedNetwork(Factory.CreateMultiLineString(mergedLines), diagnostics);
    }

    private static NodedSegmentDiagnostics DiagnoseNodedSegments(Geometry nodedLinework) =>
        DeduplicateNodedSegments(nodedLinework).Diagnostics;

    private static NodedSegmentFingerprint FingerprintNodedSegments(Geometry linework)
    {
        var segments = new HashSet<string>(StringComparer.Ordinal);
        var atomicSegmentCount = 0;
        foreach (var line in EnumerateLines(linework))
        for (var i = 0; i < line.NumPoints - 1; i++)
        {
            var first = line.GetCoordinateN(i);
            var second = line.GetCoordinateN(i + 1);
            if (first.Equals2D(second)) continue;
            atomicSegmentCount++;
            var forward = CompareCoordinates(first, second) <= 0;
            var a = forward ? first : second;
            var b = forward ? second : first;
            segments.Add(CoordinateBitsKey(a) + ":" + CoordinateBitsKey(b));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var separator = new byte[] { (byte)'\n' };
        foreach (var segment in segments.OrderBy(key => key, StringComparer.Ordinal))
        {
            hash.AppendData(System.Text.Encoding.ASCII.GetBytes(segment));
            hash.AppendData(separator);
        }
        return new NodedSegmentFingerprint(atomicSegmentCount, segments.Count,
            Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    private static int CompareCoordinates(Coordinate a, Coordinate b)
    {
        var x = a.X.CompareTo(b.X);
        return x != 0 ? x : a.Y.CompareTo(b.Y);
    }

    private static string CoordinateBitsKey(Coordinate coordinate)
    {
        var x = coordinate.X == 0 ? 0.0 : coordinate.X;
        var y = coordinate.Y == 0 ? 0.0 : coordinate.Y;
        return BitConverter.DoubleToInt64Bits(x).ToString("X16", System.Globalization.CultureInfo.InvariantCulture) +
            "," + BitConverter.DoubleToInt64Bits(y).ToString("X16", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static List<string> GetTerritoryAdjacencies(IReadOnlyDictionary<string, Geometry> territories)
    {
        var values = territories.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        var output = new List<string>();
        for (var i = 0; i < values.Length; i++)
        for (var j = i + 1; j < values.Length; j++)
        {
            if (!values[i].Value.EnvelopeInternal.Intersects(values[j].Value.EnvelopeInternal)) continue;
            try
            {
                var shared = values[i].Value.Boundary.Intersection(values[j].Value.Boundary);
                if (EnumerateLines(shared).Any(line => line.Length > 1e-10))
                    output.Add(TerritoryPairKey(values[i].Key, values[j].Key));
            }
            catch { }
        }
        return output;
    }

    private static TerritoryOverlap[] BuildTerritoryOverlapDiagnostics(
        IReadOnlyDictionary<string, Geometry> territories)
    {
        var values = territories.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        var index = new STRtree<int>();
        var prepared = new NetTopologySuite.Geometries.Prepared.IPreparedGeometry?[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i].Value.IsEmpty) continue;
            index.Insert(values[i].Value.EnvelopeInternal, i);
            prepared[i] = NetTopologySuite.Geometries.Prepared.PreparedGeometryFactory.Prepare(values[i].Value);
        }
        index.Build();

        var output = new List<TerritoryOverlap>();
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i].Value.IsEmpty) continue;
            foreach (var j in index.Query(values[i].Value.EnvelopeInternal))
            {
                if (j <= i) continue;
                try
                {
                    if (!prepared[i]!.Intersects(values[j].Value)) continue;
                }
                catch { }
                Geometry overlap;
                try
                {
                    if (prepared[i]!.Covers(values[j].Value)) overlap = values[j].Value;
                    else if (prepared[j]!.Covers(values[i].Value)) overlap = values[i].Value;
                    else overlap = SafeIntersection(values[i].Value, values[j].Value);
                }
                catch { overlap = SafeIntersection(values[i].Value, values[j].Value); }
                var areaKm2 = SphericalAreaKm2(overlap);
                if (areaKm2 <= TerritoryOverlapDiagnosticThresholdKm2) continue;
                output.Add(new TerritoryOverlap(values[i].Key, values[j].Key, areaKm2));
            }
            if ((i + 1) % 25 == 0 || i + 1 == values.Length)
                Console.WriteLine($"Territory overlap diagnostics: compared envelope candidates for {i + 1}/{values.Length} territories; pairs recorded={output.Count}.");
        }
        return output.OrderByDescending(item => item.AreaKm2)
            .ThenBy(item => item.A, StringComparer.Ordinal)
            .ThenBy(item => item.B, StringComparer.Ordinal)
            .ToArray();
    }

    private static object BuildTerritoryOverlapChangeDiagnostics(
        IReadOnlyCollection<TerritoryOverlap> sourceOverlaps,
        IReadOnlyCollection<TerritoryOverlap> reconstructedOverlaps)
    {
        var source = sourceOverlaps.ToDictionary(item => $"{item.A}|{item.B}", StringComparer.Ordinal);
        var reconstructed = reconstructedOverlaps.ToDictionary(item => $"{item.A}|{item.B}", StringComparer.Ordinal);
        var added = reconstructed.Where(item => !source.ContainsKey(item.Key)).Select(item => item.Value)
            .OrderByDescending(item => item.AreaKm2).ThenBy(item => item.A, StringComparer.Ordinal)
            .ThenBy(item => item.B, StringComparer.Ordinal).ToArray();
        var lost = source.Where(item => !reconstructed.ContainsKey(item.Key)).Select(item => item.Value)
            .OrderByDescending(item => item.AreaKm2).ThenBy(item => item.A, StringComparer.Ordinal)
            .ThenBy(item => item.B, StringComparer.Ordinal).ToArray();
        var areaChanged = source.Keys.Intersect(reconstructed.Keys, StringComparer.Ordinal)
            .Select(key => (Source: source[key], Reconstructed: reconstructed[key]))
            .Select(pair => new
            {
                territoryA = pair.Source.A,
                territoryB = pair.Source.B,
                sourceOverlapAreaKm2 = pair.Source.AreaKm2,
                reconstructedOverlapAreaKm2 = pair.Reconstructed.AreaKm2,
                areaDeltaKm2 = pair.Reconstructed.AreaKm2 - pair.Source.AreaKm2
            })
            .Where(item => Math.Abs(item.areaDeltaKm2) > TerritoryOverlapDiagnosticThresholdKm2)
            .OrderByDescending(item => Math.Abs(item.areaDeltaKm2))
            .ThenBy(item => item.territoryA, StringComparer.Ordinal)
            .ThenBy(item => item.territoryB, StringComparer.Ordinal).ToArray();

        return new
        {
            areaThresholdKm2 = TerritoryOverlapDiagnosticThresholdKm2,
            sourcePairCount = source.Count,
            reconstructedPairCount = reconstructed.Count,
            sourceOverlapAreaSumKm2 = source.Values.Sum(item => item.AreaKm2),
            reconstructedOverlapAreaSumKm2 = reconstructed.Values.Sum(item => item.AreaKm2),
            addedPairCount = added.Length,
            addedPairs = added.Take(100),
            lostPairCount = lost.Length,
            lostPairs = lost.Take(100),
            areaChangedPairCount = areaChanged.Length,
            areaChangedPairs = areaChanged.Take(100)
        };
    }

    private static HashSet<string> FindEmptyClipTerritories(Cell[] cells,
        IReadOnlyDictionary<long, Geometry> rawCells,
        IReadOnlyDictionary<string, Geometry> territories)
    {
        var output = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cell in cells)
        {
            if (!territories.TryGetValue(cell.Territory, out var territory) ||
                !rawCells.TryGetValue(cell.Id, out var raw))
            {
                output.Add(cell.Territory);
                continue;
            }

            var seed = Factory.CreatePoint(new Coordinate(cell.Longitude, cell.Latitude));
            if (territory.Covers(seed)) continue;
            if (SafeIntersection(raw, territory).IsEmpty) output.Add(cell.Territory);
        }
        return output;
    }

    private static string[] ChangedTerritoryAdjacencies(IReadOnlyCollection<string> source, IReadOnlyCollection<string> rebuilt)
    {
        return source.Except(rebuilt, StringComparer.Ordinal).Select(key => "lost:" + key)
            .Concat(rebuilt.Except(source, StringComparer.Ordinal).Select(key => "created:" + key))
            .OrderBy(key => key, StringComparer.Ordinal).ToArray();
    }

    private static object[] BuildMissingCellEdgeDiagnostics(Cell[] cells, Edge[] edges,
        IReadOnlyDictionary<string, TerritorySource> territories, IReadOnlySet<string> directTerritorialBorders)
    {
        var byId = cells.ToDictionary(cell => cell.Id);
        var output = new List<object>();
        foreach (var edge in edges.Where(edge => edge.Foreign).OrderBy(edge => edge.A).ThenBy(edge => edge.B))
        {
            if (!byId.TryGetValue(edge.A, out var a) || !byId.TryGetValue(edge.B, out var b) ||
                a.Owner == b.Owner || a.Territory == b.Territory) continue;
            Geometry shared;
            try { shared = a.Geometry.Boundary.Intersection(b.Geometry.Boundary); }
            catch { continue; }
            if (EnumerateLines(shared).Any(line => !line.IsEmpty && line.Length > 1e-10)) continue;

            var nearest = DistanceOp.NearestPoints(a.Geometry.Boundary, b.Geometry.Boundary);
            var distanceMeters = nearest.Length < 2 ? double.PositiveInfinity : HaversineKm(nearest[0], nearest[1]) * 1000.0;
            var latitude = nearest.Length < 2 ? 0 : (nearest[0].Y + nearest[1].Y) / 2.0;
            var bufferedArea = 0.0;
            try
            {
                bufferedArea = a.Geometry.Boundary.Buffer(1e-5)
                    .Intersection(b.Geometry.Boundary.Buffer(1e-5)).Area * 111.32 * 111.32 *
                    Math.Max(.01, Math.Cos(latitude * Math.PI / 180.0));
            }
            catch { }
            var aggregateExists = directTerritorialBorders.Contains(TerritoryPairKey(a.Territory, b.Territory));
            var pointOnly = !shared.IsEmpty && shared.Dimension == Dimension.Point;
            var classification = pointOnly ? "point-only-contact"
                : bufferedArea > 0 && distanceMeters <= 1.5 ? "precision-or-quantization-contact"
                : bufferedArea > 0 ? "tolerance-buffer-contact"
                : aggregateExists ? "cell-boundary-mismatch-territorial-border-exists"
                : "potential-false-adjacency-no-territorial-line";
            output.Add(new
            {
                cellA = a.Id,
                cellB = b.Id,
                territoryA = a.Territory,
                territoryB = b.Territory,
                ownerA = a.Owner,
                ownerB = b.Owner,
                intersectionType = shared.IsEmpty ? "empty" : shared.GeometryType,
                pointOnlyContact = pointOnly,
                nearestBoundaryDistanceMeters = distanceMeters,
                approximateBufferedOverlapKm2 = bufferedArea,
                aggregateTerritorialBorderExists = aggregateExists,
                classification
            });
        }
        return output.ToArray();
    }

    private static HashSet<string> BuildCellAdjacencies(IReadOnlyList<CellBuild> cells)
    {
        var index = new STRtree<int>();
        for (var i = 0; i < cells.Count; i++) index.Insert(cells[i].Geometry.EnvelopeInternal, i);
        index.Build();
        var output = new HashSet<string>(StringComparer.Ordinal);
        var adjacencyTimer = Stopwatch.StartNew();
        for (var i = 0; i < cells.Count; i++)
        {
            if (i > 0 && i % 1000 == 0)
                Console.WriteLine($"Cell adjacency audit: indexed cell {i}/{cells.Count}, pairs={output.Count}, elapsed={adjacencyTimer.Elapsed.TotalMinutes:F1} min.");
            var envelope = new Envelope(cells[i].Geometry.EnvelopeInternal);
            envelope.ExpandBy(2e-5);
            foreach (var j in index.Query(envelope))
            {
                if (j <= i) continue;
                if (SharesExactLinearBoundary(cells[i].Geometry, cells[j].Geometry))
                    output.Add(CellPairKey(cells[i].Cell.Id, cells[j].Cell.Id));
            }
        }
        Console.WriteLine($"Cell adjacency audit: complete, pairs={output.Count}, elapsed={adjacencyTimer.Elapsed.TotalMinutes:F1} min.");
        return output;
    }

    private static bool SharesExactLinearBoundary(Geometry a, Geometry b)
    {
        try
        {
            // Keep the existing candidate definition: a positive shared line longer
            // than the source coordinate precision. Do not buffer and do not invent a
            // minimum gameplay crossing length here.
            var shared = a.Boundary.Intersection(b.Boundary);
            return EnumerateLines(shared).Any(line => line.Length > 1e-6);
        }
        catch { return false; }
    }

    private static Geometry SafeIntersection(Geometry a, Geometry b)
    {
        try { return a.Intersection(b); }
        catch
        {
            System.Threading.Interlocked.Increment(ref _robustIntersectionFallbackCount);
            try { return OverlayNGRobust.Overlay(a, b, SpatialFunction.Intersection); }
            catch { return OverlayAfterPrecisionReduction(a, b, SpatialFunction.Intersection); }
        }
    }

    private static Geometry SafeDifference(Geometry a, Geometry b)
    {
        try { return a.Difference(b); }
        catch
        {
            System.Threading.Interlocked.Increment(ref _robustDifferenceFallbackCount);
            try { return OverlayNGRobust.Overlay(a, b, SpatialFunction.Difference); }
            catch { return OverlayAfterPrecisionReduction(a, b, SpatialFunction.Difference); }
        }
    }

    private static Geometry OverlayAfterPrecisionReduction(Geometry a, Geometry b, SpatialFunction operation)
    {
        System.Threading.Interlocked.Increment(ref _precisionReducedOverlayFallbackCount);
        Exception? lastError = null;
        // Remove sub-micrometre duplicate edges first; only broaden the grid if
        // the robust overlay still cannot node the repaired contours.
        foreach (var scale in new[] { 1e12, 1e10, 1e9 })
        {
            try
            {
                var precision = new PrecisionModel(scale);
                var repairedA = GeometryPrecisionReducer.Reduce(GeometryFixer.Fix(a), precision);
                var repairedB = GeometryPrecisionReducer.Reduce(GeometryFixer.Fix(b), precision);
                var result = OverlayNGRobust.Overlay(repairedA, repairedB, operation);
                if (!result.IsValid)
                    throw new InvalidOperationException($"Precision-reduced {operation} returned invalid geometry at scale {scale:G}.");
                return result;
            }
            catch (Exception error)
            {
                lastError = error;
            }
        }
        throw new InvalidOperationException("The geometry overlay remained invalid after robust noding and three topology-preserving precision retries.", lastError);
    }

    private static double FaceOverlapArea(Geometry face, Geometry territory)
    {
        try { return face.Intersection(territory).Area; }
        catch { return 0; }
    }

    private static double SphericalAreaKm2(Geometry geometry)
    {
        if (geometry.IsEmpty) return 0;
        if (geometry is Polygon polygon)
        {
            var area = SphericalRingAreaKm2(polygon.ExteriorRing);
            for (var i = 0; i < polygon.NumInteriorRings; i++) area -= SphericalRingAreaKm2(polygon.GetInteriorRingN(i));
            return Math.Max(0, area);
        }
        // Points and lines have no area. In NTS, a non-collection geometry
        // reports NumGeometries == 1 and GetGeometryN(0) returns itself, so
        // recursing over every Geometry would overflow the stack.
        if (geometry is not GeometryCollection) return 0;
        var sum = 0.0;
        for (var i = 0; i < geometry.NumGeometries; i++) sum += SphericalAreaKm2(geometry.GetGeometryN(i));
        return sum;
    }

    private static double SphericalRingAreaKm2(LineString ring)
    {
        const double earthRadiusKm = 6371.0088;
        var points = ring.Coordinates;
        if (points.Length < 4) return 0;
        var sum = 0.0;
        for (var i = 0; i < points.Length - 1; i++)
        {
            var delta = NormalizeLongitudeDelta(points[i + 1].X - points[i].X) * Math.PI / 180.0;
            var latA = points[i].Y * Math.PI / 180.0;
            var latB = points[i + 1].Y * Math.PI / 180.0;
            sum += delta * (2.0 + Math.Sin(latA) + Math.Sin(latB));
        }
        return Math.Abs(sum) * earthRadiusKm * earthRadiusKm / 2.0;
    }

    private static double BoundarySymmetricDifferenceLengthKm(Geometry before, Geometry after)
    {
        try
        {
            var changed = before.Boundary.SymmetricDifference(after.Boundary);
            return EnumerateLines(changed).Sum(line => LengthKm(line.Coordinates));
        }
        catch { return double.PositiveInfinity; }
    }

    private static int PolygonComponentCount(Geometry geometry)
    {
        if (geometry.IsEmpty) return 0;
        if (geometry is Polygon) return 1;
        if (geometry is not GeometryCollection) return 0;
        var count = 0;
        for (var i = 0; i < geometry.NumGeometries; i++) count += PolygonComponentCount(geometry.GetGeometryN(i));
        return count;
    }

    private static int PolygonHoleCount(Geometry geometry)
    {
        if (geometry.IsEmpty) return 0;
        if (geometry is Polygon polygon) return polygon.NumInteriorRings;
        if (geometry is not GeometryCollection) return 0;
        var count = 0;
        for (var i = 0; i < geometry.NumGeometries; i++) count += PolygonHoleCount(geometry.GetGeometryN(i));
        return count;
    }

    private static object? GeometryToGeoJsonObject(Geometry geometry)
    {
        var polygons = new List<Polygon>();
        CollectPolygons(geometry, polygons);
        if (polygons.Count == 0) return null;
        object Coordinates(Polygon polygon)
        {
            var rings = new List<double[][]>
            {
                polygon.ExteriorRing.Coordinates.Select(point => new[] { point.X, point.Y }).ToArray()
            };
            for (var i = 0; i < polygon.NumInteriorRings; i++)
                rings.Add(polygon.GetInteriorRingN(i).Coordinates.Select(point => new[] { point.X, point.Y }).ToArray());
            return rings.ToArray();
        }
        if (polygons.Count == 1) return new { type = "Polygon", coordinates = Coordinates(polygons[0]) };
        return new { type = "MultiPolygon", coordinates = polygons.Select(Coordinates).ToArray() };
    }

    private static void CollectPolygons(Geometry geometry, ICollection<Polygon> output)
    {
        if (geometry.IsEmpty) return;
        if (geometry is Polygon polygon) { output.Add(polygon); return; }
        if (geometry is not GeometryCollection) return;
        for (var i = 0; i < geometry.NumGeometries; i++) CollectPolygons(geometry.GetGeometryN(i), output);
    }

    private static string TerritoryPairKey(string a, string b) =>
        StringComparer.Ordinal.Compare(a, b) <= 0 ? a + "-" + b : b + "-" + a;

    private static string CellPairKey(long a, long b) => a <= b ? a + ":" + b : b + ":" + a;

    private static string PairA(string key)
    {
        var value = key[(key.IndexOf(':') + 1)..];
        if (value.StartsWith("lost:", StringComparison.Ordinal)) value = value[5..];
        if (value.StartsWith("created:", StringComparison.Ordinal)) value = value[8..];
        return value[..value.IndexOf('-')];
    }

    private static string PairB(string key)
    {
        var value = key[(key.IndexOf(':') + 1)..];
        if (value.StartsWith("lost:", StringComparison.Ordinal)) value = value[5..];
        if (value.StartsWith("created:", StringComparison.Ordinal)) value = value[8..];
        return value[(value.IndexOf('-') + 1)..];
    }

    private static FusionDiagnostics ReadFusionDiagnostics(string outDir)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "global-frontier-results.json")));
            var candidates = document.RootElement.GetProperty("pairs").EnumerateArray()
                .SelectMany(pair => pair.GetProperty("nearbyFusionCandidates").EnumerateArray())
                .ToArray();
            var potential = candidates.Where(candidate => candidate.TryGetProperty("fusionCandidate", out var value) &&
                value.ValueKind == JsonValueKind.True).ToArray();
            var clusters = potential.Select(candidate => candidate.TryGetProperty("incidenceSignature", out var signature)
                    ? signature.GetString() : null)
                .Where(signature => !string.IsNullOrEmpty(signature))
                .Distinct(StringComparer.Ordinal).Count();
            return new FusionDiagnostics(candidates.Length, potential.Length, clusters,
                candidates.Length - potential.Length);
        }
        catch { return new FusionDiagnostics(0, 0, 0, 0); }
    }

    private static object ReadBelgiumLuxembourgReference(string outDir)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "global-frontier-results.json")));
            var pair = document.RootElement.GetProperty("pairs").EnumerateArray()
                .FirstOrDefault(item => item.GetProperty("key").GetString() == "BE-LU");
            if (pair.ValueKind == JsonValueKind.Undefined)
                return new { detected = false, referenceAnchor = new[] { 5.88546, 49.64353 }, matchingCandidate = (object?)null };
            var matches = pair.GetProperty("nearbyFusionCandidates").EnumerateArray().Where(item =>
            {
                var a = item.GetProperty("cellsA").EnumerateArray().Select(value => value.GetInt64()).OrderBy(value => value).ToArray();
                var b = item.GetProperty("cellsB").EnumerateArray().Select(value => value.GetInt64()).OrderBy(value => value).ToArray();
                return a.SequenceEqual(new long[] { 2787315, 2792442 }) &&
                       b.SequenceEqual(new long[] { 2960316, 2960634 });
            }).ToArray();
            var candidate = matches.OrderBy(item => Math.Abs(item.GetProperty("distanceMeters").GetDouble() - 4380.0))
                .FirstOrDefault();
            return new
            {
                detected = matches.Length > 0,
                referenceAnchor = new[] { 5.88546, 49.64353 },
                validatedVisualJunctionDistanceMeters = 4380.0,
                matchingCandidateCount = matches.Length,
                matchingCandidate = candidate.ValueKind == JsonValueKind.Undefined ? null : (object)new
                {
                    distanceMeters = candidate.GetProperty("distanceMeters").GetDouble(),
                    cellsA = candidate.GetProperty("cellsA").EnumerateArray().Select(value => value.GetInt64()).ToArray(),
                    cellsB = candidate.GetProperty("cellsB").EnumerateArray().Select(value => value.GetInt64()).ToArray(),
                    borderPoints = new[] { candidate.GetProperty("a").Clone(), candidate.GetProperty("b").Clone() },
                    proposedCommonBorderPoint = candidate.TryGetProperty("proposedCommonBorderPoint", out var point) &&
                        point.ValueKind == JsonValueKind.Array
                            ? point.EnumerateArray().Select(value => value.GetDouble()).ToArray() : null,
                    classification = candidate.TryGetProperty("classification", out var classification)
                        ? classification.GetString() : null,
                    fusionCandidate = candidate.TryGetProperty("fusionCandidate", out var fusionCandidate) &&
                        fusionCandidate.ValueKind == JsonValueKind.True
                }
            };
        }
        catch { return new { detected = false, referenceAnchor = new[] { 5.88546, 49.64353 }, matchingCandidate = (object?)null }; }
    }
}
