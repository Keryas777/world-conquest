using System.Diagnostics;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Distance;
using NetTopologySuite.Operation.Overlay;
using NetTopologySuite.Operation.OverlayNG;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Precision;

static partial class VoronoiLab
{
    private const double Phase13EarthRadiusMeters = 6371008.8;

    private readonly record struct Phase13Vector3(double X, double Y, double Z)
    {
        public static Phase13Vector3 operator +(Phase13Vector3 a, Phase13Vector3 b) =>
            new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Phase13Vector3 operator -(Phase13Vector3 a, Phase13Vector3 b) =>
            new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Phase13Vector3 operator *(Phase13Vector3 value, double scale) =>
            new(value.X * scale, value.Y * scale, value.Z * scale);
    }

    private readonly record struct Phase13GreatCircleSegment(
        Phase13Vector3 Start,
        Phase13Vector3 End,
        Phase13Vector3 Normal);

    private static Phase13Vector3 ToPhase13UnitVector(double longitude, double latitude)
    {
        var longitudeRadians = longitude * Math.PI / 180.0;
        var latitudeRadians = latitude * Math.PI / 180.0;
        var latitudeCosine = Math.Cos(latitudeRadians);
        return new Phase13Vector3(
            latitudeCosine * Math.Cos(longitudeRadians),
            latitudeCosine * Math.Sin(longitudeRadians),
            Math.Sin(latitudeRadians));
    }

    private static Phase13Vector3 Phase13Cross(Phase13Vector3 a, Phase13Vector3 b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    private static double Phase13Dot(Phase13Vector3 a, Phase13Vector3 b) =>
        a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    private static double Phase13Norm(Phase13Vector3 value) =>
        Math.Sqrt(Phase13Dot(value, value));

    private static double Phase13Angle(Phase13Vector3 a, Phase13Vector3 b) =>
        Math.Atan2(Phase13Norm(Phase13Cross(a, b)), Math.Clamp(Phase13Dot(a, b), -1.0, 1.0));

    private static double Phase13PointDistanceMeters(Coordinate a, Coordinate b) =>
        Phase13EarthRadiusMeters * Phase13Angle(
            ToPhase13UnitVector(a.X, a.Y), ToPhase13UnitVector(b.X, b.Y));

    private static double Phase13GeometryAreaKm2(Geometry geometry)
    {
        double Area(Geometry item)
        {
            if (item is Polygon polygon)
            {
                var area = Phase13RingAreaKm2(polygon.ExteriorRing);
                for (var index = 0; index < polygon.NumInteriorRings; index++)
                    area -= Phase13RingAreaKm2(polygon.GetInteriorRingN(index));
                return Math.Max(0, area);
            }
            if (item is not GeometryCollection collection) return 0;
            var total = 0.0;
            for (var index = 0; index < collection.NumGeometries; index++)
                total += Area(collection.GetGeometryN(index));
            return total;
        }
        return Area(geometry);
    }

    private static double Phase13RingAreaKm2(LineString ring)
    {
        // Integrate x·dy - y·dx along projected lon/lat segments; this is additive when overlays split a segment.
        const double earthRadiusKm = Phase13EarthRadiusMeters / 1000.0;
        var sequence = ring.CoordinateSequence;
        if (sequence.Count < 4) return 0;
        var firstLongitude = sequence.GetX(0);
        var previousLongitude = firstLongitude;
        var previousLatitude = sequence.GetY(0) * Math.PI / 180.0;
        var twiceAreaUnitRadians = 0.0;
        for (var index = 1; index < sequence.Count; index++)
        {
            var longitude = sequence.GetX(index);
            while (longitude - previousLongitude > 180) longitude -= 360;
            while (longitude - previousLongitude < -180) longitude += 360;
            var latitude = sequence.GetY(index) * Math.PI / 180.0;
            var deltaLongitude = (longitude - previousLongitude) * Math.PI / 180.0;
            var deltaLatitude = latitude - previousLatitude;
            var halfDeltaLatitude = deltaLatitude / 2.0;
            var averageSine = Math.Sin((previousLatitude + latitude) / 2.0) *
                (Math.Abs(halfDeltaLatitude) < 1e-12
                    ? 1.0
                    : Math.Sin(halfDeltaLatitude) / halfDeltaLatitude);
            twiceAreaUnitRadians += longitude * Math.PI / 180.0 * Math.Sin(latitude) -
                previousLongitude * Math.PI / 180.0 * Math.Sin(previousLatitude) -
                2.0 * deltaLongitude * averageSine;
            previousLongitude = longitude;
            previousLatitude = latitude;
        }
        return Math.Abs(twiceAreaUnitRadians) * earthRadiusKm * earthRadiusKm / 2.0;
    }

    private static void ValidatePhase13AreaModel()
    {
        var rectangle = GeometryFactory.CreatePolygon(GeometryFactory.CreateLinearRing(new[]
        {
            new Coordinate(0, 0), new Coordinate(2, 0), new Coordinate(2, 1),
            new Coordinate(0, 1), new Coordinate(0, 0)
        }));
        var expectedRectangleArea = Math.Pow(Phase13EarthRadiusMeters / 1000.0, 2) *
            (2 * Math.PI / 180.0) * Math.Sin(Math.PI / 180.0);
        if (Math.Abs(Phase13GeometryAreaKm2(rectangle) - expectedRectangleArea) > 1e-8)
            throw new InvalidOperationException("Phase 1.3 equal-area calculation self-check failed on an analytic rectangle.");

        var unsplit = GeometryFactory.CreatePolygon(GeometryFactory.CreateLinearRing(new[]
        {
            new Coordinate(0, 0), new Coordinate(2, 2), new Coordinate(2, 4),
            new Coordinate(0, 4), new Coordinate(0, 0)
        }));
        var split = GeometryFactory.CreatePolygon(GeometryFactory.CreateLinearRing(new[]
        {
            new Coordinate(0, 0), new Coordinate(1, 1), new Coordinate(2, 2),
            new Coordinate(2, 4), new Coordinate(0, 4), new Coordinate(0, 0)
        }));
        if (Math.Abs(Phase13GeometryAreaKm2(unsplit) - Phase13GeometryAreaKm2(split)) > 1e-8)
            throw new InvalidOperationException("Phase 1.3 equal-area calculation is not stable when overlay inserts a collinear vertex.");
    }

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

    private sealed record Phase13AdjacencyGeometry(Geometry Geometry, double LengthDegrees);

    private sealed record Phase13TopologyContext(
        Geometry SourceMaskUnion,
        Geometry RebuiltMaskUnion,
        string[] SourceExactAdjacencies,
        string[] SourceToleranceAdjacencies,
        string[] RebuiltExactAdjacencies,
        string[] RebuiltToleranceAdjacencies,
        object[] SourceOverlaps,
        object[] RebuiltOverlaps,
        IReadOnlyDictionary<string, Phase13AdjacencyGeometry> SourceExactAdjacencyGeometries,
        IReadOnlyDictionary<string, Phase13AdjacencyGeometry> RebuiltExactAdjacencyGeometries,
        IReadOnlyDictionary<string, Geometry> SourceOverlapGeometries,
        IReadOnlyDictionary<string, Geometry> RebuiltOverlapGeometries,
        object[] TerritoryMetrics,
        IReadOnlyDictionary<string, (Geometry Gained, Geometry Lost)> TerritoryDifferenceGeometries,
        double CoastlineDifferenceKm,
        long CandidateAdjacencyAndCoastlineValidationMilliseconds);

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
        Phase13TopologyContext topologyContext,
        Stopwatch? exportBudgetTimer)
    {
        ValidatePhase13AreaModel();
        var total = Stopwatch.StartNew();
        var sourceGraphTimer = Stopwatch.StartNew();
        var stageTimer = Stopwatch.StartNew();
        var checkpointPath = Path.Combine(outDir, "global-frontier-phase13-checkpoint.json");
        var inputManifestPath = Path.Combine(outDir, "global-frontier-phase13-input-manifest.json");
        string graphSha256 = "";
        var branchSha = Environment.GetEnvironmentVariable("WORLD_CONQUEST_BRANCH_SHA") ??
            Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "local-unpinned";
        const string calculationVersion = "method-b-phase13-v4";
        const string phase13AreaModelVersion = "analytic-equal-area-cylindrical-lonlat-v1";
        const string cityDistanceModelVersion = "spherical-mask-boundary-v1";
        const int phase13GeoJsonCoordinateDecimals = 9;
        const string worldResidualCacheVersion = "phase13-world-residual-overlay-v1";
        long phase13RobustDifferenceFallbackCount = 0;
        long phase13PrecisionReducedDifferenceFallbackCount = 0;
        long phase13PrecisionReducedDifferenceRetryCount = 0;
        void AtomicWrite(string path, string contents)
        {
            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, contents);
            File.Move(temporaryPath, path, overwrite: true);
        }
        string ComputeFileSha256(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        string GeometrySha256(Geometry geometry)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void AppendInt32(int value)
            {
                Span<byte> bytes = stackalloc byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
                hash.AppendData(bytes);
            }
            void AppendDouble(double value)
            {
                Span<byte> bytes = stackalloc byte[sizeof(long)];
                BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(value));
                hash.AppendData(bytes);
            }
            void AppendLine(LineString line)
            {
                var sequence = line.CoordinateSequence;
                AppendInt32(sequence.Count);
                for (var index = 0; index < sequence.Count; index++)
                {
                    AppendDouble(sequence.GetX(index));
                    AppendDouble(sequence.GetY(index));
                }
            }
            void AppendGeometry(Geometry item)
            {
                var type = Encoding.UTF8.GetBytes(item.GeometryType);
                AppendInt32(type.Length);
                hash.AppendData(type);
                AppendInt32(item.SRID);
                if (item is Polygon polygon)
                {
                    AppendLine(polygon.ExteriorRing);
                    AppendInt32(polygon.NumInteriorRings);
                    for (var index = 0; index < polygon.NumInteriorRings; index++)
                        AppendLine(polygon.GetInteriorRingN(index));
                }
                else if (item is GeometryCollection collection)
                {
                    AppendInt32(collection.NumGeometries);
                    for (var index = 0; index < collection.NumGeometries; index++)
                        AppendGeometry(collection.GetGeometryN(index));
                }
                else if (item is LineString line)
                {
                    AppendLine(line);
                }
                else if (item is Point point)
                {
                    if (!point.IsEmpty)
                    {
                        AppendDouble(point.X);
                        AppendDouble(point.Y);
                    }
                }
                else if (!item.IsEmpty)
                {
                    throw new NotSupportedException($"Unsupported geometry type for Phase 1.3 cache fingerprint: {item.GeometryType}.");
                }
            }
            AppendGeometry(geometry);
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        byte[] GeometryWkb(Geometry geometry) => new NetTopologySuite.IO.WKBWriter().Write(geometry);
        string WorldResidualInputSha256(Geometry left, Geometry right)
        {
            var input = string.Join("\n", worldResidualCacheVersion, variant, graphSha256,
                JsonSerializer.Serialize(sourceHashes), GeometrySha256(left), GeometrySha256(right));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        }
        async Task<Geometry?> TryLoadWorldResidualAsync(string cacheName, Geometry left, Geometry right, string inputSha256)
        {
            var geometryPath = Path.Combine(outDir, cacheName + ".wkb");
            var metadataPath = Path.Combine(outDir, cacheName + ".json");
            if (!File.Exists(geometryPath) || !File.Exists(metadataPath)) return null;
            try
            {
                using var metadata = JsonDocument.Parse(await File.ReadAllTextAsync(metadataPath));
                var root = metadata.RootElement;
                if (root.GetProperty("schema").GetString() != "world-conquest.phase13-world-residual-cache.v1" ||
                    root.GetProperty("status").GetString() != "complete" ||
                    root.GetProperty("cacheVersion").GetString() != worldResidualCacheVersion ||
                    root.GetProperty("calculationVersion").GetString() != calculationVersion ||
                    root.GetProperty("variant").GetString() != variant ||
                    root.GetProperty("sourceGraphSha256").GetString() != graphSha256 ||
                    root.GetProperty("inputSha256").GetString() != inputSha256 ||
                    root.GetProperty("geometrySha256").GetString() != ComputeFileSha256(geometryPath))
                    return null;
                var geometry = new NetTopologySuite.IO.WKBReader().Read(await File.ReadAllBytesAsync(geometryPath));
                return geometry.IsValid ? geometry : null;
            }
            catch
            {
                return null;
            }
        }
        async Task PersistWorldResidualAsync(string cacheName, string stage, Geometry left, Geometry right, Geometry result, string inputSha256)
        {
            var geometryPath = Path.Combine(outDir, cacheName + ".wkb");
            var metadataPath = Path.Combine(outDir, cacheName + ".json");
            var temporaryGeometryPath = geometryPath + ".tmp";
            var geometryBytes = GeometryWkb(result);
            await File.WriteAllBytesAsync(temporaryGeometryPath, geometryBytes);
            File.Move(temporaryGeometryPath, geometryPath, overwrite: true);
            var metadata = new
            {
                schema = "world-conquest.phase13-world-residual-cache.v1",
                status = "complete",
                stage,
                cacheVersion = worldResidualCacheVersion,
                calculationVersion,
                branchSha,
                variant,
                sourceGraphSha256 = graphSha256,
                sourceHashes,
                inputSha256,
                leftGeometrySha256 = GeometrySha256(left),
                rightGeometrySha256 = GeometrySha256(right),
                geometrySha256 = Convert.ToHexString(SHA256.HashData(geometryBytes)).ToLowerInvariant(),
                geometryBytes = geometryBytes.Length,
                geometryIsValid = result.IsValid,
                geometryAreaKm2 = Phase13GeometryAreaKm2(result),
                generatedAtUtc = DateTime.UtcNow
            };
            await AtomicWriteAsync(metadataPath, JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }));
        }
        async Task AtomicWriteAsync(string path, string contents)
        {
            var temporaryPath = path + ".tmp";
            await File.WriteAllTextAsync(temporaryPath, contents);
            File.Move(temporaryPath, path, overwrite: true);
        }

        async Task WriteInputManifestAsync(string completedStage, params string[] paths)
        {
            var files = new List<object>();
            foreach (var path in paths.Distinct(StringComparer.Ordinal))
            {
                if (!File.Exists(path)) continue;
                files.Add(new
                {
                    name = Path.GetFileName(path),
                    bytes = new FileInfo(path).Length,
                    sha256 = ComputeFileSha256(path)
                });
            }
            var manifest = new
            {
                schema = "world-conquest.phase13-input-manifest.v1",
                status = string.Equals(completedStage, "viewer-data-complete", StringComparison.Ordinal)
                    ? "complete" : "partial",
                stage = completedStage,
                calculationVersion,
                phase13AreaModelVersion,
                cityMaskDistanceModelVersion = cityDistanceModelVersion,
                geometryCoordinateDecimals = phase13GeoJsonCoordinateDecimals,
                branchSha,
                variant,
                sourceGraphSha256 = graphSha256,
                exactAdjacencyThresholdDegrees = 1e-6,
                sourceHashes,
                files
            };
            await AtomicWriteAsync(inputManifestPath,
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        }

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
                budgetScope = exportBudgetTimer is null ? "phase13-export-local" : "phase13-export-stage",
                budgetLimitMilliseconds = (long)TimeSpan.FromMinutes(19).TotalMilliseconds,
                budgetElapsedMilliseconds = exportBudgetTimer?.ElapsedMilliseconds,
                processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64,
                details
            };
            await AtomicWriteAsync(checkpointPath,
                JsonSerializer.Serialize(checkpoint, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Phase 1.3: {stage}; total={total.Elapsed.TotalSeconds:F1}s, phase={stageTimer.Elapsed.TotalSeconds:F1}s, working-set={Process.GetCurrentProcess().WorkingSet64:N0} bytes.");
            stageTimer.Restart();
            if ((exportBudgetTimer ?? total).Elapsed > TimeSpan.FromMinutes(19))
                throw new TimeoutException($"Phase 1.3 diagnostic budget reached before {stage}; checkpoint saved at {checkpointPath}.");
        }

        await SaveCheckpoint("started");
        var graphPath = Path.Combine("docs", "voronoi-graph.json");
        var graphBytes = await File.ReadAllBytesAsync(graphPath);
        graphSha256 = Convert.ToHexString(SHA256.HashData(graphBytes)).ToLowerInvariant();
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
            var antimeridianFixture = GeometryFactory.CreatePolygon(GeometryFactory.CreateLinearRing(new[]
            {
                new Coordinate(179, 0), new Coordinate(-179, 0), new Coordinate(-179, -1),
                new Coordinate(179, -1), new Coordinate(179, 0)
            }));
            var antimeridianCheck = NearestPointOnSphericalBoundary(new Coordinate(180, 1),
                BuildSphericalBoundarySegments(antimeridianFixture));
            if (Math.Abs(Math.Abs(antimeridianCheck.Point.X) - 180) > 1e-8 ||
                Math.Abs(antimeridianCheck.Point.Y) > 1e-8 ||
                Math.Abs(antimeridianCheck.DistanceMeters - Phase13EarthRadiusMeters * Math.PI / 180.0) > 0.1)
                throw new InvalidOperationException("Spherical distance self-check failed at the antimeridian.");
            var highLatitudeFixture = GeometryFactory.CreatePolygon(GeometryFactory.CreateLinearRing(new[]
            {
                new Coordinate(-45, 80), new Coordinate(45, 80), new Coordinate(45, 81),
                new Coordinate(-45, 81), new Coordinate(-45, 80)
            }));
            var highLatitudeCheck = NearestPointOnSphericalBoundary(new Coordinate(0, 89),
                BuildSphericalBoundarySegments(highLatitudeFixture));
            if (highLatitudeCheck.Point.Y < 83.5 || highLatitudeCheck.Point.Y > 83.7 ||
                highLatitudeCheck.DistanceMeters < 580000 || highLatitudeCheck.DistanceMeters > 620000)
                throw new InvalidOperationException("Spherical distance self-check failed at high latitude.");
            var prepared = inventoryMasks.ToDictionary(item => item.Key,
                item => NetTopologySuite.Geometries.Prepared.PreparedGeometryFactory.Prepare(item.Value),
                StringComparer.OrdinalIgnoreCase);
            var sphericalBoundaries = inventoryMasks.ToDictionary(item => item.Key,
                item => BuildSphericalBoundarySegments(item.Value), StringComparer.OrdinalIgnoreCase);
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

                var (distanceMeters, nearest) = NearestPointOnSphericalBoundary(
                    coordinate, sphericalBoundaries[code]);
                var distanceDegrees = distanceMeters / Phase13EarthRadiusMeters * 180.0 / Math.PI;
                var coveringOtherMasks = index.Query(point.EnvelopeInternal)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(other => !string.Equals(other, code, StringComparison.OrdinalIgnoreCase) && prepared[other].Covers(point))
                    .OrderBy(other => other, StringComparer.Ordinal).ToArray();

                string? nearestAlternativeCode = null;
                var nearestAlternativeMeters = double.PositiveInfinity;
                var alternativeCandidates = inventoryMasks
                    .Where(other => !string.Equals(other.Key, code, StringComparison.OrdinalIgnoreCase))
                    .Select(other => (other.Key, BoundMeters: EnvelopeDistanceMeters(coordinate, other.Value.EnvelopeInternal)))
                    .OrderBy(other => other.BoundMeters)
                    .ThenBy(other => other.Key, StringComparer.Ordinal);
                foreach (var other in alternativeCandidates)
                {
                    if (other.BoundMeters > nearestAlternativeMeters + 1.0) break;
                    if (prepared[other.Key].Covers(point))
                    {
                        nearestAlternativeMeters = 0;
                        nearestAlternativeCode = other.Key;
                        break;
                    }
                    var candidate = NearestPointOnSphericalBoundary(coordinate, sphericalBoundaries[other.Key]);
                    var candidateMeters = candidate.DistanceMeters;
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
                var distanceReliabilityFlags = new List<string>();
                if (Math.Abs(city.Lat) >= 60) distanceReliabilityFlags.Add("high-latitude-great-circle-segment");
                if (Math.Abs(city.Lon) >= 170 || mask.EnvelopeInternal.Width > 180)
                    distanceReliabilityFlags.Add("antimeridian-great-circle-segment");
                var distanceReliability = distanceReliabilityFlags.Count == 0
                    ? "spherical great-circle distance; boundary segments follow consecutive source vertices"
                    : "spherical great-circle distance handles high latitude and longitude wrap; source-vertex resolution remains a limit";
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
                    distanceModelVersion = cityDistanceModelVersion,
                    distanceMethod = "minimum-spherical-distance-to-mask-boundary-great-circle-segments",
                    earthRadiusMeters = Phase13EarthRadiusMeters,
                    boundarySegmentModel = "consecutive polygon vertices interpreted as minor great-circle arcs; spherical Earth, not WGS84 ellipsoid",
                    distanceReliability, distanceReliabilityFlags,
                    nearestPointOnExpectedMask = new[] { nearest.X, nearest.Y },
                    coveredByOtherTerritoryMasks = coveringOtherMasks,
                    nearestAlternativeTerritoryCode = nearestAlternativeCode,
                    nearestAlternativeDistanceMeters = double.IsFinite(nearestAlternativeMeters)
                        ? nearestAlternativeMeters : (double?)null,
                    nearestAlternativeDistanceMethod = "minimum-spherical-distance-to-mask-boundary-great-circle-segments",
                    frontierCandidate, coastalOrIslandCandidate = !frontierCandidate,
                    geographicContextCandidate = contextCandidate,
                    probableCause, proposedCorrection, confidence
                });
                if (scanned % 100 == 0)
                {
                    Console.WriteLine($"Phase 1.3: {label} inventory scanned {scanned:N0}/{cities.Count:N0}; outside={rows.Count:N0}; {timer.Elapsed.TotalSeconds:F1}s.");
                    AtomicWrite(checkpointPath, JsonSerializer.Serialize(new
                    {
                        schema = "world-conquest.phase13-checkpoint.v1",
                        status = "running", stage = "off-mask-city-inventory", label,
                        scanned, totalCities = cities.Count, outsideCount = rows.Count,
                        partialCities = rows,
                        elapsedMilliseconds = total.ElapsedMilliseconds,
                        inventoryElapsedMilliseconds = timer.ElapsedMilliseconds,
                        processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
                    }));
                    if ((exportBudgetTimer ?? total).Elapsed > TimeSpan.FromMinutes(19))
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
        var outsideCitiesPath = Path.Combine(outDir, "global-frontier-city-mask-inventory.json");
        var outsideCitiesBeforePath = Path.Combine(outDir, "global-frontier-city-mask-inventory-before.json");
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
        await AtomicWriteAsync(outsideCitiesBeforePath, JsonSerializer.Serialize(new
        {
            schema = "world-conquest.city-mask-inventory.v2",
            generatedAtUtc = DateTime.UtcNow,
            branchSha,
            variant = "baseline-no-POSTAL-Crimea-exclusive-from-RU",
            sourceGraphSha256 = graphSha256,
            sourceHashes,
            distanceModelVersion = cityDistanceModelVersion,
            distanceModel = new
            {
                method = "minimum-spherical-distance-to-mask-boundary-great-circle-segments",
                earthRadiusMeters = Phase13EarthRadiusMeters,
                boundarySegmentModel = "consecutive polygon vertices interpreted as minor great-circle arcs; spherical Earth, not WGS84 ellipsoid"
            },
            distanceBuckets = new[] { "0-10m", "10-100m", "100m-1km", "1-10km", ">10km" },
            totalOutsideExpectedMask = baselineInventory.Rows.Count,
            cities = baselineInventory.Rows
        }, new JsonSerializerOptions { WriteIndented = true }));
        await WriteInputManifestAsync("baseline-city-mask-inventory-complete", outsideCitiesBeforePath);
        await SaveCheckpoint("baseline-city-mask-inventory-persisted", new
        {
            outsideCount = baselineInventory.Rows.Count,
            bytes = new FileInfo(outsideCitiesBeforePath).Length,
            sourceGraphSha256 = graphSha256
        });
        var correctedInventory = BuildCityInventory(masks, territoryByCityId, ownerCodeByCityId,
            "corrected-mask");
        var uncoveredCities = correctedInventory.Rows;
        var inventoryMilliseconds = baselineInventory.ElapsedMilliseconds + correctedInventory.ElapsedMilliseconds;
        await SaveCheckpoint("off-mask-city-inventory-complete", new
        {
            distanceModelVersion = cityDistanceModelVersion,
            baselineOutsideCount = baselineInventory.Rows.Count,
            baselineBucketCounts = baselineInventory.BucketCounts,
            correctedOutsideCount = uncoveredCities.Count,
            correctedBucketCounts = correctedInventory.BucketCounts,
            elapsedMilliseconds = inventoryMilliseconds
        });
        await SaveCheckpoint("city-mask-inventories-write-started", new
        {
            baselineOutsideCount = baselineInventory.Rows.Count,
            correctedOutsideCount = uncoveredCities.Count
        });
        await AtomicWriteAsync(outsideCitiesPath, JsonSerializer.Serialize(new
        {
            schema = "world-conquest.city-mask-inventory.v2",
            generatedAtUtc = DateTime.UtcNow,
            branchSha,
            variant,
            sourceGraphSha256 = graphSha256,
            sourceHashes,
            distanceModelVersion = cityDistanceModelVersion,
            distanceModel = new
            {
                method = "minimum-spherical-distance-to-mask-boundary-great-circle-segments",
                earthRadiusMeters = Phase13EarthRadiusMeters,
                boundarySegmentModel = "consecutive polygon vertices interpreted as minor great-circle arcs; spherical Earth, not WGS84 ellipsoid"
            },
            distanceBuckets = new[] { "0-10m", "10-100m", "100m-1km", "1-10km", ">10km" },
            totalOutsideExpectedMask = uncoveredCities.Count,
            cities = uncoveredCities
        }, new JsonSerializerOptions { WriteIndented = true }));
        await WriteInputManifestAsync("city-mask-inventories-complete", outsideCitiesPath, outsideCitiesBeforePath);
        await SaveCheckpoint("city-mask-inventories-persisted", new
        {
            correctedBytes = new FileInfo(outsideCitiesPath).Length,
            baselineBytes = new FileInfo(outsideCitiesBeforePath).Length,
            inputManifest = Path.GetFileName(inputManifestPath),
            sourceGraphSha256 = graphSha256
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

            var preparedGeometry = GeometryToGeoJson(clipped, phase13GeoJsonCoordinateDecimals);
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
        var experimentalGraphPath = Path.Combine(outDir, "global-frontier-experimental-voronoi-graph.json");
        await AtomicWriteAsync(experimentalGraphPath, JsonSerializer.Serialize(new
        {
            schema = "world-conquest.experimental-geographic-graph.v1",
            status = "cell-geometries-complete-adjacency-pending",
            generatedAtUtc = DateTime.UtcNow,
            variant,
            sourceGraphSha256 = graphSha256,
            cells = experimentalCellPayload
        }, new JsonSerializerOptions { WriteIndented = false }));
        await WriteInputManifestAsync("serialized-cell-geometries-complete",
            graphPath, outsideCitiesPath, outsideCitiesBeforePath, experimentalGraphPath);
        await SaveCheckpoint("experimental-cell-geometries-persisted", new
        {
            file = Path.GetFileName(experimentalGraphPath),
            bytes = new FileInfo(experimentalGraphPath).Length,
            cells = experimentalCellPayload.Count,
            invalidCellCount = serializedInvalidIds.Count,
            emptyCellCount = serializedEmptyIds.Count,
            inputManifest = Path.GetFileName(inputManifestPath),
            sourceGraphSha256 = graphSha256
        });

        var cellTerritoryCoverageTimer = Stopwatch.StartNew();
        await SaveCheckpoint("per-territory-cell-coverage-started", new { territoryCount = masks.Count });
        var perTerritoryCellCoverage = new List<object>();
        var perTerritoryCellCoverageDifferences = new List<(string TerritoryCode, string Layer, Geometry Geometry, double AreaKm2)>();
        var perTerritoryCellUnions = new Dictionary<string, Geometry>(StringComparer.OrdinalIgnoreCase);
        var perTerritoryCellGainedAreaKm2 = 0.0;
        var perTerritoryCellLostAreaKm2 = 0.0;
        foreach (var code in masks.Keys.OrderBy(code => code, StringComparer.Ordinal))
        {
            var items = phaseCells.Where(item => string.Equals(item.TerritoryCode, code, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Geometry).Where(geometry => !geometry.IsEmpty).ToArray();
            Geometry union = items.Length == 0 ? GeometryFactory.CreatePolygon() : UnaryUnionOp.Union(items);
            if (!union.IsValid) union = union.Buffer(0);
            perTerritoryCellUnions[code] = union;
            var mask = masks[code];
            var gained = SafeDifference(union, mask);
            var lost = SafeDifference(mask, union);
            var gainedAreaKm2 = Phase13GeometryAreaKm2(gained);
            var lostAreaKm2 = Phase13GeometryAreaKm2(lost);
            perTerritoryCellGainedAreaKm2 += gainedAreaKm2;
            perTerritoryCellLostAreaKm2 += lostAreaKm2;
            if (!gained.IsEmpty && gainedAreaKm2 > 0)
                perTerritoryCellCoverageDifferences.Add((code, "cell-coverage-gained", gained, gainedAreaKm2));
            if (!lost.IsEmpty && lostAreaKm2 > 0)
                perTerritoryCellCoverageDifferences.Add((code, "cell-coverage-lost", lost, lostAreaKm2));
            perTerritoryCellCoverage.Add(new
            {
                territoryCode = code,
                cellCount = selected[code].Count,
                emptyCellCount = selected[code].Count - items.Length,
                unionValid = union.IsValid,
                sourceMaskAreaKm2 = Phase13GeometryAreaKm2(mask),
                cellUnionAreaKm2 = Phase13GeometryAreaKm2(union),
                gainedAreaKm2,
                lostAreaKm2,
                symmetricDifferenceAreaKm2 = gainedAreaKm2 + lostAreaKm2,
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
            gainedAreaKm2 = perTerritoryCellGainedAreaKm2,
            lostAreaKm2 = perTerritoryCellLostAreaKm2,
            differenceGeometryCount = perTerritoryCellCoverageDifferences.Count,
            elapsedMilliseconds = cellTerritoryCoverageTimer.ElapsedMilliseconds
        });
        var cellCoveragePath = Path.Combine(outDir, "global-frontier-inspection-cell-coverage.geojson");
        var cellCoverageProgressPath = Path.Combine(outDir, "global-frontier-inspection-cell-coverage.progress.ndjson");
        var cellCoverageProgressMetadataPath = Path.Combine(outDir, "global-frontier-inspection-cell-coverage.progress.json");
        var cellCoverageCompatibilityPayload = JsonSerializer.Serialize(new
        {
            calculationVersion,
            phase13AreaModelVersion,
            variant,
            sourceGraphSha256 = graphSha256,
            sourceHashes
        });
        var cellCoverageCompatibilitySha256 = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(cellCoverageCompatibilityPayload))).ToLowerInvariant();
        var expectedCellCoverageKeys = perTerritoryCellCoverageDifferences
            .Select(item => $"{item.TerritoryCode}|{item.Layer}")
            .ToHashSet(StringComparer.Ordinal);
        var persistedCellCoverageKeys = new HashSet<string>(StringComparer.Ordinal);
        var resumedFromBranchSha = (string?)null;
        var progressCompatible = false;
        if (File.Exists(cellCoverageProgressPath) && File.Exists(cellCoverageProgressMetadataPath))
        {
            try
            {
                using var progressMetadata = JsonDocument.Parse(await File.ReadAllTextAsync(cellCoverageProgressMetadataPath));
                var progressRoot = progressMetadata.RootElement;
                progressCompatible =
                    progressRoot.TryGetProperty("calculationVersion", out var progressVersion) &&
                    progressVersion.GetString() == calculationVersion &&
                    progressRoot.TryGetProperty("variant", out var progressVariant) &&
                    progressVariant.GetString() == variant &&
                    progressRoot.TryGetProperty("sourceGraphSha256", out var progressGraphSha) &&
                    progressGraphSha.GetString() == graphSha256 &&
                    progressRoot.TryGetProperty("compatibilitySha256", out var progressCompatibilitySha) &&
                    progressCompatibilitySha.GetString() == cellCoverageCompatibilitySha256;
                if (progressCompatible)
                {
                    if (progressRoot.TryGetProperty("branchSha", out var progressBranchSha))
                        resumedFromBranchSha = progressBranchSha.GetString();
                    var validLineCount = 0;
                    var invalidTail = false;
                    foreach (var line in File.ReadLines(cellCoverageProgressPath))
                    {
                        try
                        {
                            var separator = line.IndexOf('\t');
                            if (separator != 64) throw new InvalidDataException("Malformed coverage progress record.");
                            var digest = line[..separator];
                            var featureJson = line[(separator + 1)..];
                            var actualDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(featureJson)))
                                .ToLowerInvariant();
                            if (!string.Equals(digest, actualDigest, StringComparison.Ordinal))
                                throw new InvalidDataException("Coverage progress record checksum mismatch.");
                            using var featureDocument = JsonDocument.Parse(featureJson);
                            var properties = featureDocument.RootElement.GetProperty("properties");
                            var key = $"{properties.GetProperty("territoryCode").GetString()}|{properties.GetProperty("layer").GetString()}";
                            if (!expectedCellCoverageKeys.Contains(key) || !persistedCellCoverageKeys.Add(key))
                                throw new InvalidDataException("Unexpected or duplicate coverage progress feature.");
                            validLineCount++;
                        }
                        catch
                        {
                            invalidTail = true;
                            break;
                        }
                    }
                    if (invalidTail)
                    {
                        var recoveredPath = cellCoverageProgressPath + ".recovered";
                        await using (var recoveredStream = new FileStream(recoveredPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        await using (var recoveredWriter = new StreamWriter(recoveredStream, new UTF8Encoding(false), 65536))
                        {
                            var copied = 0;
                            foreach (var line in File.ReadLines(cellCoverageProgressPath))
                            {
                                if (copied++ >= validLineCount) break;
                                await recoveredWriter.WriteLineAsync(line);
                            }
                            await recoveredWriter.FlushAsync();
                            recoveredStream.Flush(flushToDisk: true);
                        }
                        File.Move(recoveredPath, cellCoverageProgressPath, overwrite: true);
                    }
                }
            }
            catch
            {
                progressCompatible = false;
                persistedCellCoverageKeys.Clear();
                resumedFromBranchSha = null;
            }
        }
        if (!progressCompatible)
        {
            persistedCellCoverageKeys.Clear();
            resumedFromBranchSha = null;
            await AtomicWriteAsync(cellCoverageProgressPath, string.Empty);
        }
        var cellCoverageProgressTimer = Stopwatch.StartNew();
        await SaveCheckpoint("cell-coverage-geojson-export-started", new
        {
            territoryCount = perTerritoryCellCoverage.Count,
            differenceGeometryCount = perTerritoryCellCoverageDifferences.Count,
            compatiblePersistedGeometryCount = persistedCellCoverageKeys.Count,
            resumedFromBranchSha,
            progressFile = Path.GetFileName(cellCoverageProgressPath)
        });
        async Task PersistCoverageProgressMetadataAsync(string status)
        {
            await AtomicWriteAsync(cellCoverageProgressMetadataPath, JsonSerializer.Serialize(new
            {
                schema = "world-conquest.phase13-cell-coverage-progress.v1",
                status,
                calculationVersion,
                phase13AreaModelVersion,
                branchSha,
                resumedFromBranchSha,
                variant,
                sourceGraphSha256 = graphSha256,
                sourceHashes,
                compatibilitySha256 = cellCoverageCompatibilitySha256,
                persistedGeometryCount = persistedCellCoverageKeys.Count,
                expectedGeometryCount = expectedCellCoverageKeys.Count,
                progressFileSha256 = status == "complete" ? ComputeFileSha256(cellCoverageProgressPath) : null,
                generatedAtUtc = DateTime.UtcNow
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        await PersistCoverageProgressMetadataAsync("running");
        var newlySerializedCoverageGeometryCount = 0;
        var coverageFeatureOptions = new JsonSerializerOptions { WriteIndented = false };
        await using (var progressStream = new FileStream(cellCoverageProgressPath, FileMode.Append, FileAccess.Write, FileShare.Read))
        await using (var progressWriter = new StreamWriter(progressStream, new UTF8Encoding(false), 65536))
        {
            foreach (var item in perTerritoryCellCoverageDifferences)
            {
                var key = $"{item.TerritoryCode}|{item.Layer}";
                if (persistedCellCoverageKeys.Contains(key)) continue;
                var feature = new
                {
                    type = "Feature",
                    properties = new
                    {
                        territoryCode = item.TerritoryCode,
                        areaKm2 = item.AreaKm2,
                        comparison = item.Layer == "cell-coverage-gained"
                            ? "regenerated-cell-union-minus-experimental-mask"
                            : "experimental-mask-minus-regenerated-cell-union",
                        category = item.Layer,
                        severity = item.AreaKm2 >= 10000 ? "critical" : item.AreaKm2 >= 100 ? "high" : item.AreaKm2 >= 1 ? "medium" : "low",
                        layer = item.Layer
                    },
                    geometry = GeometryToGeoJson(item.Geometry, phase13GeoJsonCoordinateDecimals)
                };
                var featureJson = JsonSerializer.Serialize(feature, coverageFeatureOptions);
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(featureJson))).ToLowerInvariant();
                await progressWriter.WriteAsync(digest);
                await progressWriter.WriteAsync('\t');
                await progressWriter.WriteLineAsync(featureJson);
                persistedCellCoverageKeys.Add(key);
                newlySerializedCoverageGeometryCount++;
                if (newlySerializedCoverageGeometryCount % 25 == 0)
                {
                    await progressWriter.FlushAsync();
                    progressStream.Flush(flushToDisk: true);
                    await PersistCoverageProgressMetadataAsync("running");
                    await SaveCheckpoint("cell-coverage-geometry-export-progress", new
                    {
                        completedGeometryCount = persistedCellCoverageKeys.Count,
                        expectedGeometryCount = expectedCellCoverageKeys.Count,
                        newlySerializedCoverageGeometryCount,
                        progressBytes = new FileInfo(cellCoverageProgressPath).Length,
                        elapsedMilliseconds = cellCoverageProgressTimer.ElapsedMilliseconds,
                        inputFile = Path.GetFileName(cellCoverageProgressPath),
                        metadataFile = Path.GetFileName(cellCoverageProgressMetadataPath)
                    });
                    Console.WriteLine($"Phase 1.3: cell coverage GeoJSON persisted {persistedCellCoverageKeys.Count}/{expectedCellCoverageKeys.Count}; {cellCoverageProgressTimer.Elapsed.TotalSeconds:F1}s.");
                }
            }
            await progressWriter.FlushAsync();
            progressStream.Flush(flushToDisk: true);
        }
        if (persistedCellCoverageKeys.Count != expectedCellCoverageKeys.Count)
            throw new InvalidOperationException($"Cell coverage export persisted {persistedCellCoverageKeys.Count}/{expectedCellCoverageKeys.Count} geometries.");
        await PersistCoverageProgressMetadataAsync("complete");
        async Task WriteFeatureCollectionFromProgressAsync(string outputPath, object metadata, string progressPath)
        {
            var temporaryPath = outputPath + ".tmp";
            await using (var outputStream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
            await using (var outputWriter = new StreamWriter(outputStream, new UTF8Encoding(false), 65536))
            {
                await outputWriter.WriteAsync("{\"type\":\"FeatureCollection\",\"metadata\":");
                await outputWriter.WriteAsync(JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = false }));
                await outputWriter.WriteAsync(",\"features\":[");
                var firstFeature = true;
                foreach (var line in File.ReadLines(progressPath))
                {
                    var separator = line.IndexOf('\t');
                    if (separator != 64) throw new InvalidDataException("Malformed cell coverage progress record during final export.");
                    if (!firstFeature) await outputWriter.WriteAsync(',');
                    await outputWriter.WriteAsync(line[(separator + 1)..]);
                    firstFeature = false;
                }
                await outputWriter.WriteAsync("]}");
                await outputWriter.FlushAsync();
                outputStream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, outputPath, overwrite: true);
        }
        await SaveCheckpoint("cell-coverage-geojson-finalization-started", new
        {
            geometryCount = persistedCellCoverageKeys.Count,
            elapsedMilliseconds = cellCoverageProgressTimer.ElapsedMilliseconds
        });
        var cellCoverageMetadata = new
        {
            schema = "world-conquest.phase13-cell-coverage.v1",
            status = "stage-complete",
            stage = "per-territory-cell-coverage-complete",
            generatedAtUtc = DateTime.UtcNow,
            branchSha,
            resumedFromBranchSha,
            calculationVersion,
            areaModelVersion = phase13AreaModelVersion,
            geometryCoordinateDecimals = phase13GeoJsonCoordinateDecimals,
            variant,
            sourceGraphSha256 = graphSha256,
            sourceHashes,
            sourceMaskPositiveAreaOverlapPairCount = topologyContext.SourceOverlapGeometries.Count,
            territoryCount = perTerritoryCellCoverage.Count,
            gainedAreaKm2 = perTerritoryCellGainedAreaKm2,
            lostAreaKm2 = perTerritoryCellLostAreaKm2,
            differenceGeometryCount = persistedCellCoverageKeys.Count,
            elapsedMilliseconds = cellTerritoryCoverageTimer.ElapsedMilliseconds,
            territoryMetrics = perTerritoryCellCoverage
        };
        await WriteFeatureCollectionFromProgressAsync(cellCoveragePath, cellCoverageMetadata, cellCoverageProgressPath);
        await SaveCheckpoint("cell-coverage-geojson-export-complete", new
        {
            geometryCount = persistedCellCoverageKeys.Count,
            bytes = new FileInfo(cellCoveragePath).Length,
            sha256 = ComputeFileSha256(cellCoveragePath),
            elapsedMilliseconds = cellCoverageProgressTimer.ElapsedMilliseconds
        });
        await WriteInputManifestAsync("per-territory-cell-coverage-complete",
            graphPath, outsideCitiesPath, outsideCitiesBeforePath, experimentalGraphPath,
            cellCoveragePath, cellCoverageProgressPath, cellCoverageProgressMetadataPath);
        await SaveCheckpoint("per-territory-cell-coverage-persisted", new
        {
            file = Path.GetFileName(cellCoveragePath),
            bytes = new FileInfo(cellCoveragePath).Length,
            sha256 = ComputeFileSha256(cellCoveragePath),
            territoryCount = perTerritoryCellCoverage.Count,
            differenceGeometryCount = persistedCellCoverageKeys.Count,
            progressFile = Path.GetFileName(cellCoverageProgressPath),
            progressMetadataFile = Path.GetFileName(cellCoverageProgressMetadataPath),
            inputManifest = Path.GetFileName(inputManifestPath)
        });

        var sameTerritoryCellOverlapPairCount = 0;
        var sameTerritoryCellOverlapAreaKm2 = 0.0;
        var crossTerritoryCellOverlapPairCount = 0;
        var crossTerritoryCellOverlapAreaKm2 = 0.0;
        var cellOverlapIntersectionExceptionCount = 0;
        var cellOverlapIntersectionExceptionSamples = new List<object>();
        var overlapDiagnostics = new List<object>();
        var cellOverlapGeometries = new Dictionary<(long A, long B), Geometry>();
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
                        var areaKm2 = Phase13GeometryAreaKm2(overlap);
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
                        var cellIdA = phaseCells[i].City.Id;
                        var cellIdB = phaseCells[j].City.Id;
                        var pair = cellIdA <= cellIdB ? (cellIdA, cellIdB) : (cellIdB, cellIdA);
                        if (areaKm2 > 0.01 || overlapDiagnostics.Count < 100)
                        {
                            overlapDiagnostics.Add(new
                            {
                                cellA = cellIdA,
                                cellB = cellIdB,
                                territoryA = phaseCells[i].TerritoryCode,
                                territoryB = phaseCells[j].TerritoryCode,
                                sameTerritory,
                                areaKm2
                            });
                            cellOverlapGeometries[pair] = overlap;
                        }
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

        await SaveCheckpoint("experimental-cell-graph-write-started", new
        {
            cellCount = experimentalCellPayload.Count,
            adjacencyCount = reconstructedAdjacencyPairs.Count
        });
        var experimentalGraph = new
        {
            schema = "world-conquest.experimental-geographic-graph.v1",
            status = "complete",
            generatedAtUtc = DateTime.UtcNow,
            variant,
            sourceGraphSha256 = graphSha256,
            geometryCoordinateDecimals = phase13GeoJsonCoordinateDecimals,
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
        await AtomicWriteAsync(experimentalGraphPath,
            JsonSerializer.Serialize(experimentalGraph, new JsonSerializerOptions { WriteIndented = false }));
        await WriteInputManifestAsync("serialized-cell-graph-complete",
            outsideCitiesPath, outsideCitiesBeforePath, experimentalGraphPath);
        await SaveCheckpoint("experimental-cell-graph-persisted", new
        {
            bytes = new FileInfo(experimentalGraphPath).Length,
            cellCount = experimentalCellPayload.Count,
            adjacencyCount = reconstructedAdjacencyPairs.Count,
            inputManifest = Path.GetFileName(inputManifestPath),
            cellGraphSha256 = ComputeFileSha256(experimentalGraphPath)
        });

        object? ToVisualGeoJson(Geometry geometry)
        {
            if (geometry.IsEmpty) return null;
            if (geometry is Polygon || geometry is MultiPolygon)
                return GeometryToGeoJson(geometry, phase13GeoJsonCoordinateDecimals);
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

        var territoryFeatureTimer = Stopwatch.StartNew();
        var territoryFeatures = new List<object>();
        var territoryFeatureIndex = 0;
        foreach (var item in publishedTerritories.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            territoryFeatures.Add(Feature("published-source-territory", item.Value,
                new Dictionary<string, object?> { ["territoryCode"] = item.Key }));
            territoryFeatureIndex++;
            if (territoryFeatureIndex % 100 == 0)
                Console.WriteLine($"Phase 1.3: viewer territory layers {territoryFeatureIndex:N0}/972; {territoryFeatureTimer.Elapsed.TotalSeconds:F1}s.");
        }
        foreach (var item in baselineMasks.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            territoryFeatures.Add(Feature("baseline-mask", item.Value,
                new Dictionary<string, object?> { ["territoryCode"] = item.Key }));
            territoryFeatureIndex++;
            if (territoryFeatureIndex % 100 == 0)
                Console.WriteLine($"Phase 1.3: viewer territory layers {territoryFeatureIndex:N0}/972; {territoryFeatureTimer.Elapsed.TotalSeconds:F1}s.");
        }
        foreach (var item in masks.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            territoryFeatures.Add(Feature("experimental-mask", item.Value,
                new Dictionary<string, object?> { ["territoryCode"] = item.Key }));
            territoryFeatureIndex++;
            if (territoryFeatureIndex % 100 == 0)
                Console.WriteLine($"Phase 1.3: viewer territory layers {territoryFeatureIndex:N0}/972; {territoryFeatureTimer.Elapsed.TotalSeconds:F1}s.");
        }
        foreach (var item in rebuiltTerritories.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            territoryFeatures.Add(Feature("method-b-reconstructed-territory", item.Value,
                new Dictionary<string, object?> { ["territoryCode"] = item.Key }));
            territoryFeatureIndex++;
            if (territoryFeatureIndex % 100 == 0)
                Console.WriteLine($"Phase 1.3: viewer territory layers {territoryFeatureIndex:N0}/972; {territoryFeatureTimer.Elapsed.TotalSeconds:F1}s.");
        }
        await SaveCheckpoint("viewer-territory-base-layers-complete", new
        {
            featureCount = territoryFeatures.Count,
            elapsedMilliseconds = territoryFeatureTimer.ElapsedMilliseconds
        });

        var maskCorrectionTimer = Stopwatch.StartNew();
        var maskCorrectionRows = new List<object>();
        var methodBTerritoryMetrics = topologyContext.TerritoryMetrics.ToDictionary(
            row => (string)row.GetType().GetProperty("territoryCode")!.GetValue(row)!,
            row => row,
            StringComparer.Ordinal);
        var maskCorrectionIndex = 0;
        foreach (var code in masks.Keys.OrderBy(code => code, StringComparer.Ordinal))
        {
            maskCorrectionIndex++;
            if (!baselineMasks.TryGetValue(code, out var baseline)) continue;
            var corrected = masks[code];
            var baselineEqual = corrected.EqualsTopologically(baseline);
            var gained = baselineEqual ? GeometryFactory.CreatePolygon() : SafeDifference(corrected, baseline);
            var lost = baselineEqual ? GeometryFactory.CreatePolygon() : SafeDifference(baseline, corrected);
            var gainedArea = baselineEqual ? 0 : Phase13GeometryAreaKm2(gained);
            var lostArea = baselineEqual ? 0 : Phase13GeometryAreaKm2(lost);
            maskCorrectionRows.Add(new { territoryCode = code, gainedAreaKm2 = gainedArea, lostAreaKm2 = lostArea });
            if (gainedArea > 0.000001)
                territoryFeatures.Add(Feature("surface-gained", gained,
                    new Dictionary<string, object?> { ["territoryCode"] = code, ["areaKm2"] = gainedArea, ["comparison"] = "corrected-minus-baseline" }));
            if (lostArea > 0.000001)
                territoryFeatures.Add(Feature("surface-lost", lost,
                    new Dictionary<string, object?> { ["territoryCode"] = code, ["areaKm2"] = lostArea, ["comparison"] = "baseline-minus-corrected" }));

            var methodBMetric = methodBTerritoryMetrics[code];
            var methodBGainedArea = Convert.ToDouble(methodBMetric.GetType().GetProperty("gainedAreaKm2")!.GetValue(methodBMetric), CultureInfo.InvariantCulture);
            var methodBLostArea = Convert.ToDouble(methodBMetric.GetType().GetProperty("lostAreaKm2")!.GetValue(methodBMetric), CultureInfo.InvariantCulture);
            var methodBDifference = topologyContext.TerritoryDifferenceGeometries[code];
            var methodBGained = methodBDifference.Gained;
            var methodBLost = methodBDifference.Lost;
            if (methodBGainedArea > 0.000001)
                territoryFeatures.Add(Feature("surface-gained", methodBGained,
                    new Dictionary<string, object?> { ["territoryCode"] = code, ["areaKm2"] = methodBGainedArea, ["comparison"] = "method-b-minus-mask" }));
            if (methodBLostArea > 0.000001)
                territoryFeatures.Add(Feature("surface-lost", methodBLost,
                    new Dictionary<string, object?> { ["territoryCode"] = code, ["areaKm2"] = methodBLostArea, ["comparison"] = "mask-minus-method-b" }));
            if (maskCorrectionIndex % 25 == 0)
            {
                Console.WriteLine($"Phase 1.3: mask difference visualization {maskCorrectionIndex:N0}/243; {maskCorrectionTimer.Elapsed.TotalSeconds:F1}s.");
                await SaveCheckpoint("mask-difference-visualization-in-progress", new
                {
                    completedTerritories = maskCorrectionIndex, totalTerritories = masks.Count,
                    featureCount = territoryFeatures.Count,
                    elapsedMilliseconds = maskCorrectionTimer.ElapsedMilliseconds
                });
            }
        }
        await SaveCheckpoint("mask-difference-visualization-complete", new
        {
            territoryCount = maskCorrectionRows.Count,
            methodBDifferenceGeometryCacheEntries = topologyContext.TerritoryDifferenceGeometries.Count,
            methodBDifferenceGeometriesRendered = topologyContext.TerritoryDifferenceGeometries.Values.Count(item =>
                !item.Gained.IsEmpty || !item.Lost.IsEmpty),
            elapsedMilliseconds = maskCorrectionTimer.ElapsedMilliseconds
        });
        var territoryGeoJson = JsonSerializer.Serialize(new
        {
            type = "FeatureCollection",
            metadata = new { variant, graphSha256, generatedAtUtc = DateTime.UtcNow, layers = new[]
                { "published-source-territory", "baseline-mask", "experimental-mask", "method-b-reconstructed-territory", "surface-gained", "surface-lost" } },
            features = territoryFeatures
        }, new JsonSerializerOptions { WriteIndented = false });
        var territoryPath = Path.Combine(outDir, "global-frontier-inspection-territories.geojson");
        await SaveCheckpoint("territory-geojson-write-started", new
        {
            featureCount = territoryFeatures.Count,
            estimatedCharacters = territoryGeoJson.Length
        });
        await AtomicWriteAsync(territoryPath, territoryGeoJson);
        await WriteInputManifestAsync("territory-geometries-complete",
            graphPath, outsideCitiesPath, outsideCitiesBeforePath, experimentalGraphPath, territoryPath, cellCoveragePath, cellCoverageProgressPath, cellCoverageProgressMetadataPath);
        await SaveCheckpoint("territory-geojson-write-complete", new
        {
            featureCount = territoryFeatures.Count,
            bytes = new FileInfo(territoryPath).Length
        });

        var topologyFeatures = new List<object>();
        var sourceOverlapFeatures = new List<object>();
        var rebuiltOverlapFeatures = new List<object>();
        var territorialTopologyTimer = Stopwatch.StartNew();
        var territorialAdjacencyIntersectionExceptionCount = 0;
        var territorialAdjacencyIntersectionExceptionSamples = new List<string>();
        var spatialVisualizationCacheMissCount = 0;
        var sourceMaskUnion = topologyContext.SourceMaskUnion;
        var rebuiltMaskUnion = topologyContext.RebuiltMaskUnion;
        foreach (var line in EnumerateLines(sourceMaskUnion.Boundary))
            topologyFeatures.Add(Feature("coastline", line, new Dictionary<string, object?> { ["version"] = "experimental-mask" }));
        foreach (var line in EnumerateLines(rebuiltMaskUnion.Boundary))
            topologyFeatures.Add(Feature("coastline", line, new Dictionary<string, object?> { ["version"] = "method-b" }));
        var territorialAdjacencies = topologyContext.SourceExactAdjacencies.ToList();
        var toleranceAdjacencies = topologyContext.SourceToleranceAdjacencies.ToList();
        var topologyFeatureTimer = Stopwatch.StartNew();
        void AddAdjacencyFeature(string key, bool reconstructed, bool exact)
        {
            var pair = key.Split('-', 2);
            if (pair.Length != 2) return;
            var geometries = reconstructed ? rebuiltTerritories : masks;
            if (!geometries.TryGetValue(pair[0], out var first) || !geometries.TryGetValue(pair[1], out var second)) return;
            var layer = reconstructed ? "reconstructed-shared-border" : "shared-border";
            var toleranceLayer = reconstructed ? "reconstructed-tolerance-only-adjacency" : "tolerance-only-adjacency";
            var exactFlag = exact;
            Geometry shared;
            double? exactLengthDegrees = null;
            if (exact)
            {
                var geometryCache = reconstructed
                    ? topologyContext.RebuiltExactAdjacencyGeometries
                    : topologyContext.SourceExactAdjacencyGeometries;
                if (geometryCache.TryGetValue(key, out var cachedBoundary))
                {
                    shared = cachedBoundary.Geometry;
                    exactLengthDegrees = cachedBoundary.LengthDegrees;
                }
                else
                {
                    spatialVisualizationCacheMissCount++;
                    try
                    {
                        shared = first.Boundary.Intersection(second.Boundary);
                        exactLengthDegrees = EnumerateLines(shared).Sum(line => line.Length);
                    }
                    catch (Exception error)
                    {
                        territorialAdjacencyIntersectionExceptionCount++;
                        if (territorialAdjacencyIntersectionExceptionSamples.Count < 100)
                            territorialAdjacencyIntersectionExceptionSamples.Add((reconstructed ? "method-B:" : "") + key + ": " + error.Message);
                        return;
                    }
                }
            }
            else
            {
                var nearest = DistanceOp.NearestPoints(first.Boundary, second.Boundary);
                shared = nearest.Length > 1 ? GeometryFactory.CreateLineString(nearest) : first.Boundary;
            }
            topologyFeatures.Add(Feature(exact ? layer : toleranceLayer, shared, new Dictionary<string, object?>
            {
                ["territoryA"] = pair[0], ["territoryB"] = pair[1], ["exact"] = exactFlag,
                ["lengthDegrees"] = exactLengthDegrees,
                ["category"] = exact ? "shared-border" : "tolerance-adjacency",
                ["severity"] = exact ? "info" : "low"
            }));
        }
        for (var i = 0; i < territorialAdjacencies.Count; i++)
        {
            AddAdjacencyFeature(territorialAdjacencies[i], reconstructed: false, exact: true);
            if ((i + 1) % 50 == 0)
                await SaveCheckpoint("source-adjacency-visualization-in-progress", new
                {
                    completedAdjacencies = i + 1, totalAdjacencies = territorialAdjacencies.Count,
                    elapsedMilliseconds = territorialTopologyTimer.ElapsedMilliseconds
                });
        }
        foreach (var key in toleranceAdjacencies) AddAdjacencyFeature(key, reconstructed: false, exact: false);

        var reconstructedTerritorialAdjacencies = topologyContext.RebuiltExactAdjacencies.ToList();
        var reconstructedToleranceAdjacencies = topologyContext.RebuiltToleranceAdjacencies.ToList();
        for (var i = 0; i < reconstructedTerritorialAdjacencies.Count; i++)
        {
            AddAdjacencyFeature(reconstructedTerritorialAdjacencies[i], reconstructed: true, exact: true);
            if ((i + 1) % 50 == 0)
                await SaveCheckpoint("method-b-adjacency-visualization-in-progress", new
                {
                    completedAdjacencies = i + 1, totalAdjacencies = reconstructedTerritorialAdjacencies.Count,
                    elapsedMilliseconds = territorialTopologyTimer.ElapsedMilliseconds
                });
        }
        foreach (var key in reconstructedToleranceAdjacencies) AddAdjacencyFeature(key, reconstructed: true, exact: false);
        var rebuiltOverlapRows = topologyContext.RebuiltOverlaps;
        var methodBOverlapPairCount = rebuiltOverlapRows.Count(row =>
        {
            var area = row.GetType().GetProperty("areaKm2")?.GetValue(row);
            return area is not null && Convert.ToDouble(area, CultureInfo.InvariantCulture) > 0;
        });

        /* Precomputed by the method-B qualification immediately above.  Reuse its exact
           adjacency/overlap audits here so the visualization export does not run the
           same 243×243 overlay a second time. */
        var territoryMaskOverlapRows = topologyContext.SourceOverlaps;
        var territoryMaskOverlapPairCount = territoryMaskOverlapRows.Count(row =>
        {
            var area = row.GetType().GetProperty("areaKm2")?.GetValue(row);
            return area is not null && Convert.ToDouble(area, CultureInfo.InvariantCulture) > 0;
        });
        var territoryMaskPairwiseOverlapAreaKm2 = territoryMaskOverlapRows.Sum(row =>
        {
            var area = row.GetType().GetProperty("areaKm2")?.GetValue(row);
            return area is null ? 0 : Convert.ToDouble(area, CultureInfo.InvariantCulture);
        });
        foreach (var row in territoryMaskOverlapRows)
        {
            var type = row.GetType();
            if (type.GetProperty("areaKm2")?.GetValue(row) is not double areaKm2 || areaKm2 <= 0) continue;
            var firstCode = (string)type.GetProperty("a")!.GetValue(row)!;
            var secondCode = (string)type.GetProperty("b")!.GetValue(row)!;
            if (!masks.TryGetValue(firstCode, out var first) || !masks.TryGetValue(secondCode, out var second)) continue;
            Geometry overlap;
            try
            {
                if (!topologyContext.SourceOverlapGeometries.TryGetValue(firstCode + "-" + secondCode, out overlap!))
                {
                    spatialVisualizationCacheMissCount++;
                    overlap = first.Intersection(second);
                }
            }
            catch
            {
                territorialAdjacencyIntersectionExceptionCount++;
                if (territorialAdjacencyIntersectionExceptionSamples.Count < 100)
                    territorialAdjacencyIntersectionExceptionSamples.Add(firstCode + "-" + secondCode + ": overlap visualization failed");
                continue;
            }
            var overlapFeature = Feature("territory-overlap", overlap, new Dictionary<string, object?>
            {
                ["territoryA"] = firstCode,
                ["territoryB"] = secondCode,
                ["areaKm2"] = areaKm2,
                ["category"] = "mask-overlap",
                ["severity"] = areaKm2 >= 10000 ? "critical" : areaKm2 >= 1 ? "high" : "low"
            });
            topologyFeatures.Add(overlapFeature);
            sourceOverlapFeatures.Add(overlapFeature);
        }
        await SaveCheckpoint("source-topology-visualization-complete", new
        {
            exactAdjacencies = territorialAdjacencies.Count,
            toleranceOnlyAdjacencies = toleranceAdjacencies.Count,
            positiveOverlapPairs = territoryMaskOverlapPairCount,
            methodBOverlapPairs = methodBOverlapPairCount,
            sourceExactAdjacencyGeometryCacheEntries = topologyContext.SourceExactAdjacencyGeometries.Count,
            methodBExactAdjacencyGeometryCacheEntries = topologyContext.RebuiltExactAdjacencyGeometries.Count,
            overlapGeometryCacheEntries = topologyContext.SourceOverlapGeometries.Count + topologyContext.RebuiltOverlapGeometries.Count,
            cacheMissCount = spatialVisualizationCacheMissCount,
            elapsedMilliseconds = topologyFeatureTimer.ElapsedMilliseconds
        });
        foreach (var row in rebuiltOverlapRows)
        {
            var type = row.GetType();
            if (type.GetProperty("areaKm2")?.GetValue(row) is not double areaKm2 || areaKm2 <= 0) continue;
            var firstCode = (string)type.GetProperty("a")!.GetValue(row)!;
            var secondCode = (string)type.GetProperty("b")!.GetValue(row)!;
            if (!rebuiltTerritories.TryGetValue(firstCode, out var first) ||
                !rebuiltTerritories.TryGetValue(secondCode, out var second)) continue;
            Geometry overlap;
            try
            {
                if (!topologyContext.RebuiltOverlapGeometries.TryGetValue(firstCode + "-" + secondCode, out overlap!))
                {
                    spatialVisualizationCacheMissCount++;
                    overlap = first.Intersection(second);
                }
            }
            catch { continue; }
            var overlapFeature = Feature("reconstructed-territory-overlap", overlap, new Dictionary<string, object?>
            {
                ["territoryA"] = firstCode,
                ["territoryB"] = secondCode,
                ["areaKm2"] = areaKm2,
                ["category"] = "method-b-mask-overlap",
                ["severity"] = areaKm2 >= 10000 ? "critical" : areaKm2 >= 1 ? "high" : "low"
            });
            topologyFeatures.Add(overlapFeature);
            rebuiltOverlapFeatures.Add(overlapFeature);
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
        var historicalAdjacencyTimer = Stopwatch.StartNew();
        var historicalAdjacencyIndex = 0;
        foreach (var key in publishedTerritoryAdjacencies.OrderBy(value => value, StringComparer.Ordinal))
        {
            historicalAdjacencyIndex++;
            var codes = key.Split('-', 2);
            if (codes.Length != 2 || !baselineMasks.TryGetValue(codes[0], out var baselineA) ||
                !baselineMasks.TryGetValue(codes[1], out var baselineB) ||
                !masks.TryGetValue(codes[0], out var correctedA) || !masks.TryGetValue(codes[1], out var correctedB))
                continue;
            var baselineExact = BaselineMaskAdjacency(baselineA, baselineB);
            var correctedExact = exactMaskSet.Contains(key);
            var sourceEdgeCount = historicalPairCellEdgeCounts.GetValueOrDefault(key);
            var nearest = DistanceOp.NearestPoints(baselineA.Boundary, baselineB.Boundary);
            var gapMeters = nearest.Length > 1 ? Phase13PointDistanceMeters(nearest[0], nearest[1]) : (double?)null;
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
            if (historicalAdjacencyIndex % 25 == 0)
            {
                Console.WriteLine($"Phase 1.3: historical adjacency review {historicalAdjacencyIndex:N0}/{publishedTerritoryAdjacencies.Length}; {historicalAdjacencyTimer.Elapsed.TotalSeconds:F1}s.");
                await SaveCheckpoint("historical-adjacency-review-in-progress", new
                {
                    completedPairs = historicalAdjacencyIndex,
                    totalPairs = publishedTerritoryAdjacencies.Length,
                    elapsedMilliseconds = historicalAdjacencyTimer.ElapsedMilliseconds
                });
            }
        }
        await SaveCheckpoint("historical-adjacency-review-complete", new
        {
            reviewedPairs = historicalAdjacencyIndex,
            elapsedMilliseconds = historicalAdjacencyTimer.ElapsedMilliseconds
        });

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
        await SaveCheckpoint("topology-geojson-write-started", new
        {
            featureCount = topologyFeatures.Count,
            elapsedMilliseconds = territorialTopologyMilliseconds
        });
        await AtomicWriteAsync(topologyPath, JsonSerializer.Serialize(new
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
            coastlineDifferenceKm = topologyContext.CoastlineDifferenceKm
            },
            features = topologyFeatures
        }));
        await SaveCheckpoint("topology-geojson-write-complete", new
        {
            featureCount = topologyFeatures.Count,
            bytes = new FileInfo(topologyPath).Length,
            elapsedMilliseconds = territorialTopologyMilliseconds
        });
        await WriteInputManifestAsync("territory-topology-complete",
            graphPath, outsideCitiesPath, outsideCitiesBeforePath, experimentalGraphPath,
            territoryPath, topologyPath, cellCoveragePath, cellCoverageProgressPath, cellCoverageProgressMetadataPath);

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
            "distanceMeters", "distanceDegrees", "distanceTier", "distanceModelVersion", "distanceMethod", "earthRadiusMeters", "boundarySegmentModel", "distanceReliability", "distanceReliabilityFlags", "nearestPointOnExpectedMask",
            "coveredByOtherTerritoryMasks", "nearestAlternativeTerritoryCode", "nearestAlternativeDistanceMeters", "nearestAlternativeDistanceMethod",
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
        await AtomicWriteAsync(inventoryCsvPath, csv.ToString());

        var inventoryBeforeCsvPath = Path.Combine(outDir, "global-frontier-city-mask-inventory-before.csv");
        var beforeCsv = new StringBuilder();
        beforeCsv.AppendLine(string.Join(",", inventoryFields));
        foreach (var row in baselineInventory.Rows)
        {
            var rowElement = JsonSerializer.SerializeToElement(row);
            beforeCsv.AppendLine(string.Join(",", inventoryFields.Select(field =>
                CsvValue(rowElement.TryGetProperty(field, out var value) ? value.ToString() : ""))));
        }
        await AtomicWriteAsync(inventoryBeforeCsvPath, beforeCsv.ToString());

        var diagnostics = new List<object>();
        var phaseCellsById = phaseCells.ToDictionary(item => item.City.Id);
        diagnostics.AddRange(sourceOverlapFeatures);
        diagnostics.AddRange(rebuiltOverlapFeatures);
        // Per-territory cell coverage geometries are persisted separately and loaded by the viewer.
        // Keeping them out of this diagnostic collection prevents a second GeoJSON conversion.

        diagnostics.AddRange(overlapDiagnostics.Select(row =>
        {
            var cellA = (long)row.GetType().GetProperty("cellA")!.GetValue(row)!;
            var cellB = (long)row.GetType().GetProperty("cellB")!.GetValue(row)!;
            var pair = new Dictionary<long, Phase13CellGeometry>
            {
                [cellA] = phaseCellsById[cellA],
                [cellB] = phaseCellsById[cellB]
            };
            var key = cellA <= cellB ? (cellA, cellB) : (cellB, cellA);
            var geometry = cellOverlapGeometries[key];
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
                AtomicWrite(checkpointPath, JsonSerializer.Serialize(new
                {
                    schema = "world-conquest.phase13-checkpoint.v1", status = "running",
                    stage = "published-cell-off-mask-components", scanned = sourceCellIndex,
                    totalCells = graphCells.Length, largeComponents = sourceOutsideComponents.Count,
                    elapsedMilliseconds = total.ElapsedMilliseconds,
                    stageElapsedMilliseconds = sourceOutsideTimer.ElapsedMilliseconds,
                    processWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64
                }));
                if ((exportBudgetTimer ?? total).Elapsed > TimeSpan.FromMinutes(19))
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
                var areaKm2 = Phase13GeometryAreaKm2(component);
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
        await SaveCheckpoint("world-cell-union-started", new
        {
            inputCellCount = phaseCells.Count,
            nonEmptyCellCount = phaseCells.Count(item => !item.Geometry.IsEmpty),
            elapsedMilliseconds = cellUnionTimer.ElapsedMilliseconds
        });
        var nonEmptyCellGeometries = perTerritoryCellUnions.Values.Where(geometry => !geometry.IsEmpty).ToArray();
        var generatedCellUnion = nonEmptyCellGeometries.Length == 0
            ? GeometryFactory.CreatePolygon()
            : UnaryUnionOp.Union(nonEmptyCellGeometries);
        if (!generatedCellUnion.IsValid) generatedCellUnion = generatedCellUnion.Buffer(0);
        await SaveCheckpoint("world-cell-union-complete", new
        {
            inputCellCount = nonEmptyCellGeometries.Length,
            componentCount = CountPolygonParts(generatedCellUnion),
            elapsedMilliseconds = cellUnionTimer.ElapsedMilliseconds
        });
        await SaveCheckpoint("world-cell-coverage-difference-started", new
        {
            generatedCellUnionAreaKm2 = Phase13GeometryAreaKm2(generatedCellUnion),
            sourceMaskUnionAreaKm2 = Phase13GeometryAreaKm2(sourceMaskUnion),
            sourceMaskPositiveAreaOverlapPairCount = topologyContext.SourceOverlapGeometries.Count,
            territoryGainedAreaKm2 = perTerritoryCellGainedAreaKm2,
            territoryLostAreaKm2 = perTerritoryCellLostAreaKm2,
            territoryDifferenceGeometryCount = perTerritoryCellCoverageDifferences.Count,
            crossTerritoryOverlapPairCount = crossTerritoryCellOverlapPairCount,
            crossTerritoryOverlapAreaKm2 = crossTerritoryCellOverlapAreaKm2,
            cellOverlapIntersectionExceptionCount
        });
        var cellCoverageDifferenceTimer = Stopwatch.StartNew();
        var robustDifferenceCountAtWorldCoverageStart = phase13RobustDifferenceFallbackCount;
        var precisionDifferenceCountAtWorldCoverageStart = phase13PrecisionReducedDifferenceFallbackCount;
        var precisionRetryCountAtWorldCoverageStart = phase13PrecisionReducedDifferenceRetryCount;
        var sourceMaskPositiveAreaOverlapPairCount = topologyContext.SourceOverlapGeometries.Count;
        var worldCoverageDifferenceFallbackReasons = new List<string>();
        if (sourceMaskPositiveAreaOverlapPairCount > 0)
            worldCoverageDifferenceFallbackReasons.Add("positive-source-mask-overlap");
        if (crossTerritoryCellOverlapPairCount > 0)
            worldCoverageDifferenceFallbackReasons.Add("positive-cross-territory-cell-overlap");
        if (cellOverlapIntersectionExceptionCount > 0)
            worldCoverageDifferenceFallbackReasons.Add("unresolved-cell-overlap-intersections");
        var usedTerritoryPartitionedDifference = worldCoverageDifferenceFallbackReasons.Count == 0;
        var territorialGainGeometries = perTerritoryCellCoverageDifferences
            .Where(item => item.Layer == "cell-coverage-gained" && !item.Geometry.IsEmpty)
            .Select(item => item.Geometry).ToArray();
        var territorialLossGeometries = perTerritoryCellCoverageDifferences
            .Where(item => item.Layer == "cell-coverage-lost" && !item.Geometry.IsEmpty)
            .Select(item => item.Geometry).ToArray();
        var worldDifferenceTimer = Stopwatch.StartNew();
        await SaveCheckpoint("world-cell-coverage-global-difference-started", new
        {
            differenceMethod = usedTerritoryPartitionedDifference
                ? "sum-of-per-territory-differences-with-disjoint-mask-partition+independent-world-union-area-identity"
                : "territorial-difference-unions-corrected-against-world-unions+independent-world-union-area-identity",
            sourceMaskPositiveAreaOverlapPairCount,
            crossTerritoryCellOverlapPairCount,
            crossTerritoryCellOverlapAreaKm2,
            cellOverlapIntersectionExceptionCount,
            fallbackReasons = worldCoverageDifferenceFallbackReasons,
            territoryGainGeometryCount = territorialGainGeometries.Length,
            territoryLossGeometryCount = territorialLossGeometries.Length
        });
        Geometry maskWorldGain;
        Geometry maskWorldLoss;
        double worldCoverageGainKm2;
        double worldCoverageLossKm2;
        if (usedTerritoryPartitionedDifference)
        {
            // With disjoint source masks, no positive-area cross-territory cell overlap, and a complete
            // intersection audit, territorial differences partition the world coverage exactly. Reuse their
            // measured areas and reference persisted per-territory features instead of dissolving them again.
            maskWorldGain = GeometryFactory.CreateGeometryCollection(territorialGainGeometries);
            maskWorldLoss = GeometryFactory.CreateGeometryCollection(territorialLossGeometries);
            worldCoverageGainKm2 = perTerritoryCellGainedAreaKm2;
            worldCoverageLossKm2 = perTerritoryCellLostAreaKm2;
        }
        else
        {
            // For overlapping inputs, derive the exact world differences from the persisted territorial
            // differences, then remove regions covered by any source mask or regenerated cell. This keeps
            // the world-union identity while avoiding a dissolve of the full world cell union against masks.
            Geometry UnionCoverageGeometries(IEnumerable<Geometry> source)
            {
                var parts = source.Where(geometry => !geometry.IsEmpty).ToArray();
                if (parts.Length == 0) return GeometryFactory.CreatePolygon();
                var union = UnaryUnionOp.Union(parts);
                return union.IsValid ? union : union.Buffer(0);
            }

            await SaveCheckpoint("world-cell-coverage-gain-union-started", new
            {
                inputGeometryCount = territorialGainGeometries.Length
            });
            var territorialGainUnion = UnionCoverageGeometries(territorialGainGeometries);
            await SaveCheckpoint("world-cell-coverage-gain-union-complete", new
            {
                componentCount = CountPolygonParts(territorialGainUnion),
                areaKm2 = Phase13GeometryAreaKm2(territorialGainUnion),
                elapsedMilliseconds = worldDifferenceTimer.ElapsedMilliseconds
            });

            await SaveCheckpoint("world-cell-coverage-loss-union-started", new
            {
                inputGeometryCount = territorialLossGeometries.Length
            });
            var territorialLossUnion = UnionCoverageGeometries(territorialLossGeometries);
            await SaveCheckpoint("world-cell-coverage-loss-union-complete", new
            {
                componentCount = CountPolygonParts(territorialLossUnion),
                areaKm2 = Phase13GeometryAreaKm2(territorialLossUnion),
                elapsedMilliseconds = worldDifferenceTimer.ElapsedMilliseconds
            });

            await SaveCheckpoint("world-cell-coverage-global-residual-correction-started", new
            {
                sourceMaskUnionComponentCount = CountPolygonParts(sourceMaskUnion),
                generatedCellUnionComponentCount = CountPolygonParts(generatedCellUnion),
                gainUnionComponentCount = CountPolygonParts(territorialGainUnion),
                lossUnionComponentCount = CountPolygonParts(territorialLossUnion)
            });
            var gainCacheName = "global-frontier-inspection-world-cell-gain-residual";
            var gainInputSha256 = WorldResidualInputSha256(territorialGainUnion, sourceMaskUnion);
            await SaveCheckpoint("world-cell-coverage-gain-residual-started", new
            {
                leftComponentCount = CountPolygonParts(territorialGainUnion),
                rightComponentCount = CountPolygonParts(sourceMaskUnion),
                inputSha256 = gainInputSha256,
                cacheGeometry = gainCacheName + ".wkb"
            });
            var cachedGain = await TryLoadWorldResidualAsync(gainCacheName, territorialGainUnion, sourceMaskUnion, gainInputSha256);
            var gainCacheReused = cachedGain is not null;
            maskWorldGain = cachedGain ?? (territorialGainUnion.IsEmpty
                ? GeometryFactory.CreatePolygon()
                : SafeDifference(territorialGainUnion, sourceMaskUnion));
            if (!gainCacheReused)
                await PersistWorldResidualAsync(gainCacheName, "world-cell-gain-minus-source-mask", territorialGainUnion, sourceMaskUnion, maskWorldGain, gainInputSha256);
            await SaveCheckpoint("world-cell-coverage-gain-residual-complete", new
            {
                reusedCompatibleCache = gainCacheReused,
                componentCount = CountPolygonParts(maskWorldGain),
                areaKm2 = Phase13GeometryAreaKm2(maskWorldGain),
                inputSha256 = gainInputSha256,
                cacheGeometryBytes = new FileInfo(Path.Combine(outDir, gainCacheName + ".wkb")).Length,
                cacheGeometrySha256 = ComputeFileSha256(Path.Combine(outDir, gainCacheName + ".wkb")),
                cacheMetadataSha256 = ComputeFileSha256(Path.Combine(outDir, gainCacheName + ".json")),
                robustDifferenceFallbackCount = phase13RobustDifferenceFallbackCount - robustDifferenceCountAtWorldCoverageStart,
                precisionReducedDifferenceFallbackCount = phase13PrecisionReducedDifferenceFallbackCount - precisionDifferenceCountAtWorldCoverageStart,
                precisionReducedDifferenceRetryCount = phase13PrecisionReducedDifferenceRetryCount - precisionRetryCountAtWorldCoverageStart
            });

            var lossCacheName = "global-frontier-inspection-world-cell-loss-residual";
            var lossInputSha256 = WorldResidualInputSha256(territorialLossUnion, generatedCellUnion);
            await SaveCheckpoint("world-cell-coverage-loss-residual-started", new
            {
                leftComponentCount = CountPolygonParts(territorialLossUnion),
                rightComponentCount = CountPolygonParts(generatedCellUnion),
                inputSha256 = lossInputSha256,
                cacheGeometry = lossCacheName + ".wkb"
            });
            var cachedLoss = await TryLoadWorldResidualAsync(lossCacheName, territorialLossUnion, generatedCellUnion, lossInputSha256);
            var lossCacheReused = cachedLoss is not null;
            maskWorldLoss = cachedLoss ?? (territorialLossUnion.IsEmpty
                ? GeometryFactory.CreatePolygon()
                : SafeDifference(territorialLossUnion, generatedCellUnion));
            if (!lossCacheReused)
                await PersistWorldResidualAsync(lossCacheName, "world-cell-loss-minus-regenerated-cell-union", territorialLossUnion, generatedCellUnion, maskWorldLoss, lossInputSha256);
            await SaveCheckpoint("world-cell-coverage-loss-residual-complete", new
            {
                reusedCompatibleCache = lossCacheReused,
                componentCount = CountPolygonParts(maskWorldLoss),
                areaKm2 = Phase13GeometryAreaKm2(maskWorldLoss),
                inputSha256 = lossInputSha256,
                cacheGeometryBytes = new FileInfo(Path.Combine(outDir, lossCacheName + ".wkb")).Length,
                cacheGeometrySha256 = ComputeFileSha256(Path.Combine(outDir, lossCacheName + ".wkb")),
                cacheMetadataSha256 = ComputeFileSha256(Path.Combine(outDir, lossCacheName + ".json")),
                robustDifferenceFallbackCount = phase13RobustDifferenceFallbackCount - robustDifferenceCountAtWorldCoverageStart,
                precisionReducedDifferenceFallbackCount = phase13PrecisionReducedDifferenceFallbackCount - precisionDifferenceCountAtWorldCoverageStart,
                precisionReducedDifferenceRetryCount = phase13PrecisionReducedDifferenceRetryCount - precisionRetryCountAtWorldCoverageStart
            });
            worldCoverageGainKm2 = Phase13GeometryAreaKm2(maskWorldGain);
            worldCoverageLossKm2 = Phase13GeometryAreaKm2(maskWorldLoss);
            await SaveCheckpoint("world-cell-coverage-global-residual-correction-complete", new
            {
                gainedCoverageKm2 = worldCoverageGainKm2,
                lostCoverageKm2 = worldCoverageLossKm2,
                elapsedMilliseconds = worldDifferenceTimer.ElapsedMilliseconds,
                robustDifferenceFallbackCount = phase13RobustDifferenceFallbackCount - robustDifferenceCountAtWorldCoverageStart,
                precisionReducedDifferenceFallbackCount = phase13PrecisionReducedDifferenceFallbackCount - precisionDifferenceCountAtWorldCoverageStart,
                precisionReducedDifferenceRetryCount = phase13PrecisionReducedDifferenceRetryCount - precisionRetryCountAtWorldCoverageStart
            });
        }
        var worldAreaDifferenceKm2 = Phase13GeometryAreaKm2(sourceMaskUnion) - Phase13GeometryAreaKm2(generatedCellUnion);
        var worldAreaIdentityResidualKm2 = Math.Abs(worldAreaDifferenceKm2 - (worldCoverageLossKm2 - worldCoverageGainKm2));
        if (worldAreaIdentityResidualKm2 > 0.001)
            throw new InvalidOperationException("Global cell coverage differs from the independent world-union area check by " +
                worldAreaIdentityResidualKm2.ToString("R", CultureInfo.InvariantCulture) + " km².");
        var coverageDifferenceMethod = usedTerritoryPartitionedDifference
            ? "sum-of-per-territory-differences-with-disjoint-mask-partition+independent-world-union-area-identity"
            : "territorial-difference-unions-corrected-against-world-unions+independent-world-union-area-identity";
        await SaveCheckpoint("world-cell-coverage-global-difference-complete", new
        {
            gainedCoverageKm2 = worldCoverageGainKm2,
            lostCoverageKm2 = worldCoverageLossKm2,
            areaIdentityResidualKm2 = worldAreaIdentityResidualKm2,
            elapsedMilliseconds = worldDifferenceTimer.ElapsedMilliseconds,
            robustDifferenceFallbackCount = phase13RobustDifferenceFallbackCount - robustDifferenceCountAtWorldCoverageStart,
            precisionReducedDifferenceFallbackCount = phase13PrecisionReducedDifferenceFallbackCount - precisionDifferenceCountAtWorldCoverageStart,
            precisionReducedDifferenceRetryCount = phase13PrecisionReducedDifferenceRetryCount - precisionRetryCountAtWorldCoverageStart
        });
        await SaveCheckpoint("world-cell-coverage-difference-complete", new
        {
            gainedCoverageKm2 = worldCoverageGainKm2,
            lostCoverageKm2 = worldCoverageLossKm2,
            territoryPartitionedDifference = usedTerritoryPartitionedDifference,
            differenceMethod = coverageDifferenceMethod,
            fallbackReasons = worldCoverageDifferenceFallbackReasons,
            sourceMaskPositiveAreaOverlapPairCount,
            crossTerritoryCellOverlapPairCount,
            crossTerritoryCellOverlapAreaKm2,
            cellOverlapIntersectionExceptionCount,
            areaIdentityResidualKm2 = worldAreaIdentityResidualKm2,
            elapsedMilliseconds = cellCoverageDifferenceTimer.ElapsedMilliseconds,
            robustDifferenceFallbackCount = phase13RobustDifferenceFallbackCount - robustDifferenceCountAtWorldCoverageStart,
            precisionReducedDifferenceFallbackCount = phase13PrecisionReducedDifferenceFallbackCount - precisionDifferenceCountAtWorldCoverageStart,
            precisionReducedDifferenceRetryCount = phase13PrecisionReducedDifferenceRetryCount - precisionRetryCountAtWorldCoverageStart
        });

        var worldCoveragePath = Path.Combine(outDir, "global-frontier-inspection-world-coverage.geojson");
        var worldCoverageFeatures = new List<object>();
        await SaveCheckpoint("world-cell-coverage-geojson-export-started", new
        {
            gainedCoverageKm2 = worldCoverageGainKm2,
            lostCoverageKm2 = worldCoverageLossKm2,
            differenceMethod = coverageDifferenceMethod
        });
        if (!usedTerritoryPartitionedDifference && !maskWorldGain.IsEmpty && worldCoverageGainKm2 > 0)
            worldCoverageFeatures.Add(new
            {
                type = "Feature",
                properties = new { areaKm2 = worldCoverageGainKm2, category = "world-cell-coverage", layer = "world-cell-coverage-gained" },
                geometry = GeometryToGeoJson(maskWorldGain, phase13GeoJsonCoordinateDecimals)
            });
        if (!usedTerritoryPartitionedDifference && !maskWorldLoss.IsEmpty && worldCoverageLossKm2 > 0)
            worldCoverageFeatures.Add(new
            {
                type = "Feature",
                properties = new { areaKm2 = worldCoverageLossKm2, category = "world-cell-coverage", layer = "world-cell-coverage-lost" },
                geometry = GeometryToGeoJson(maskWorldLoss, phase13GeoJsonCoordinateDecimals)
            });
        await AtomicWriteAsync(worldCoveragePath, JsonSerializer.Serialize(new
        {
            type = "FeatureCollection",
            metadata = new
            {
                schema = "world-conquest.phase13-world-cell-coverage.v1",
                status = "stage-complete",
                stage = "world-cell-coverage-difference-complete",
                generatedAtUtc = DateTime.UtcNow,
                branchSha,
                calculationVersion,
                areaModelVersion = phase13AreaModelVersion,
                geometryCoordinateDecimals = phase13GeoJsonCoordinateDecimals,
                variant,
                sourceGraphSha256 = graphSha256,
                sourceHashes,
                method = coverageDifferenceMethod,
                sourceMaskPositiveAreaOverlapPairCount,
                crossTerritoryCellOverlapPairCount,
                crossTerritoryCellOverlapAreaKm2,
                cellOverlapIntersectionExceptionCount,
                fallbackReasons = worldCoverageDifferenceFallbackReasons,
                territoryPartitionedDifference = usedTerritoryPartitionedDifference,
                sourceMaskUnionAreaKm2 = Phase13GeometryAreaKm2(sourceMaskUnion),
                generatedCellUnionAreaKm2 = Phase13GeometryAreaKm2(generatedCellUnion),
                robustDifferenceFallbackCount = phase13RobustDifferenceFallbackCount - robustDifferenceCountAtWorldCoverageStart,
                precisionReducedDifferenceFallbackCount = phase13PrecisionReducedDifferenceFallbackCount - precisionDifferenceCountAtWorldCoverageStart,
                precisionReducedDifferenceRetryCount = phase13PrecisionReducedDifferenceRetryCount - precisionRetryCountAtWorldCoverageStart,
                gainedAreaKm2 = worldCoverageGainKm2,
                lostAreaKm2 = worldCoverageLossKm2,
                differenceGeometryCount = worldCoverageFeatures.Count,
                referenceGeometryCount = usedTerritoryPartitionedDifference ? perTerritoryCellCoverageDifferences.Count : 0,
                geometrySourceFile = usedTerritoryPartitionedDifference ? Path.GetFileName(cellCoveragePath) : null,
                geometrySourceLayers = usedTerritoryPartitionedDifference
                    ? new[] { "cell-coverage-gained", "cell-coverage-lost" }
                    : Array.Empty<string>(),
                worldAreaIdentityResidualKm2,
                territoryMetricsFile = Path.GetFileName(cellCoveragePath)
            },
            features = worldCoverageFeatures
        }, new JsonSerializerOptions { WriteIndented = false }));
        await WriteInputManifestAsync("world-cell-coverage-complete",
            graphPath, outsideCitiesPath, outsideCitiesBeforePath, experimentalGraphPath,
            cellCoveragePath, cellCoverageProgressPath, cellCoverageProgressMetadataPath, worldCoveragePath);
        await SaveCheckpoint("world-cell-coverage-persisted", new
        {
            file = Path.GetFileName(worldCoveragePath),
            bytes = new FileInfo(worldCoveragePath).Length,
            sha256 = ComputeFileSha256(worldCoveragePath),
            featureCount = worldCoverageFeatures.Count,
            gainedAreaKm2 = worldCoverageGainKm2,
            lostAreaKm2 = worldCoverageLossKm2,
            differenceMethod = coverageDifferenceMethod,
            inputManifest = Path.GetFileName(inputManifestPath)
        });
        // World coverage polygons are read from their dedicated C# GeoJSON file.
        (int Count, double AreaKm2) AddWorldUnionHoleDiagnostics(Geometry union, string version)
        {
            var count = 0;
            var areaSumKm2 = 0.0;
            foreach (var polygon in EnumeratePolygons(union))
            for (var ringIndex = 0; ringIndex < polygon.NumInteriorRings; ringIndex++)
            {
                var ring = polygon.GetInteriorRingN(ringIndex);
                var holePolygon = GeometryFactory.CreatePolygon(GeometryFactory.CreateLinearRing(ring.Coordinates));
                var areaKm2 = Phase13GeometryAreaKm2(holePolygon);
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
        await SaveCheckpoint("diagnostics-geojson-write-started", new
        {
            featureCount = diagnostics.Count,
            elapsedMilliseconds = cellUnionTimer.ElapsedMilliseconds
        });
        await AtomicWriteAsync(diagnosticsPath,
            JsonSerializer.Serialize(new { type = "FeatureCollection", features = diagnostics }));
        var worldCellCoverageMilliseconds = cellUnionTimer.ElapsedMilliseconds;
        await SaveCheckpoint("diagnostics-geojson-write-complete", new
        {
            featureCount = diagnostics.Count,
            bytes = new FileInfo(diagnosticsPath).Length,
            elapsedMilliseconds = worldCellCoverageMilliseconds
        });
        await WriteInputManifestAsync("viewer-data-complete",
            graphPath, outsideCitiesPath, outsideCitiesBeforePath, inventoryCsvPath, inventoryBeforeCsvPath,
            experimentalGraphPath, territoryPath, topologyPath, cellCoveragePath, cellCoverageProgressPath,
            cellCoverageProgressMetadataPath, worldCoveragePath, diagnosticsPath,
            Path.Combine(outDir, "global-frontier-inspection-world-cell-gain-residual.wkb"),
            Path.Combine(outDir, "global-frontier-inspection-world-cell-gain-residual.json"),
            Path.Combine(outDir, "global-frontier-inspection-world-cell-loss-residual.wkb"),
            Path.Combine(outDir, "global-frontier-inspection-world-cell-loss-residual.json"));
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
            cellUnionAreaKm2 = Phase13GeometryAreaKm2(generatedCellUnion),
            gainedCoverageKm2 = worldCoverageGainKm2,
            lostCoverageKm2 = worldCoverageLossKm2,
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
            calculationVersion,
            phase13AreaModelVersion,
            cityMaskDistanceModelVersion = cityDistanceModelVersion,
            cityMaskDistanceMethod = "minimum-spherical-distance-to-mask-boundary-great-circle-segments",
            cityMaskDistanceEarthRadiusMeters = Phase13EarthRadiusMeters,
            geometryCoordinateDecimals = phase13GeoJsonCoordinateDecimals,
            sourceHashes,
            inputManifestFile = Path.GetFileName(inputManifestPath),
            inputManifestSha256 = ComputeFileSha256(inputManifestPath),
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
                coastlineDifferenceKm = topologyContext.CoastlineDifferenceKm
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
                gainedAreaKm2 = topologyContext.TerritoryMetrics.Sum(row =>
                    Convert.ToDouble(row.GetType().GetProperty("gainedAreaKm2")!.GetValue(row), CultureInfo.InvariantCulture)),
                lostAreaKm2 = topologyContext.TerritoryMetrics.Sum(row =>
                    Convert.ToDouble(row.GetType().GetProperty("lostAreaKm2")!.GetValue(row), CultureInfo.InvariantCulture)),
                territories = topologyContext.TerritoryMetrics,
                surfaceDifferenceGeometryProvenance = new
                {
                    computedBy = "Method B CandidateDifference against the same corrected mask and rebuilt territory",
                    sourceVariant = variant,
                    territoryCacheEntries = topologyContext.TerritoryDifferenceGeometries.Count,
                    reusedByViewerWithoutRecomputation = true,
                    renderedGeometryAreaThresholdKm2 = 0.000001
                },
                lostAdjacencies = lostTerritoryAdjacencies,
                addedAdjacencies = addedTerritoryAdjacencies,
                exactMaskAdjacencyCount = territorialAdjacencies.Count,
                toleranceOnlyMaskAdjacencyCount = toleranceAdjacencies.Count,
                exactMethodBAdjacencyCount = reconstructedTerritorialAdjacencies.Count,
                toleranceOnlyMethodBAdjacencyCount = reconstructedToleranceAdjacencies.Count,
                sourceOverlaps = territoryMaskOverlapRows,
                methodBOverlaps = rebuiltOverlapRows,
                historicalGraphAdjacencyCount = publishedTerritoryAdjacencies.Length,
                lostHistoricalAdjacencies,
                addedHistoricalAdjacencies
            },
            cityMaskInventory = new
            {
                distanceModelVersion = cityDistanceModelVersion,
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
                worldCellUnionAreaKm2 = Phase13GeometryAreaKm2(generatedCellUnion),
                sourceMaskUnionAreaKm2 = Phase13GeometryAreaKm2(sourceMaskUnion),
                worldCoverageGainKm2,
                worldCoverageLossKm2,
                worldCoverageDifferenceMethod = coverageDifferenceMethod,
                worldCoverageDifferenceFallbackReasons,
                territoryPartitionedDifference = usedTerritoryPartitionedDifference,
                worldAreaIdentityResidualKm2,
                sourceMaskPositiveAreaOverlapPairCount,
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
            territoryCellCoverage = new
            {
                gainedAreaKm2 = allTerritoryAreaMetrics.Sum(row =>
                    Convert.ToDouble(row.GetType().GetProperty("gainedAreaKm2")!.GetValue(row), CultureInfo.InvariantCulture)),
                lostAreaKm2 = allTerritoryAreaMetrics.Sum(row =>
                    Convert.ToDouble(row.GetType().GetProperty("lostAreaKm2")!.GetValue(row), CultureInfo.InvariantCulture)),
                territoryMetrics = allTerritoryAreaMetrics,
                differencesFile = Path.GetFileName(cellCoveragePath),
                globalCoverageFile = Path.GetFileName(worldCoveragePath),
                globalGainedAreaKm2 = worldCoverageGainKm2,
                globalLostAreaKm2 = worldCoverageLossKm2,
                globalDifferenceMethod = coverageDifferenceMethod,
                worldAreaIdentityResidualKm2,
                sourceMaskPositiveAreaOverlapPairCount
            },
            files = new[]
            {
                Path.GetFileName(territoryPath),
                Path.GetFileName(topologyPath),
                Path.GetFileName(cellCoveragePath),
                Path.GetFileName(worldCoveragePath),
                Path.GetFileName(experimentalGraphPath),
                Path.GetFileName(outsideCitiesPath),
                Path.GetFileName(outsideCitiesBeforePath),
                Path.GetFileName(inventoryCsvPath),
                Path.GetFileName(inventoryBeforeCsvPath),
                Path.GetFileName(diagnosticsPath),
                Path.GetFileName(inputManifestPath),
                Path.GetFileName(checkpointPath)
            },
            timings = new
            {
                sourceGraphLoadingMilliseconds = sourceGraphMilliseconds,
                candidateTerritorialAdjacencyAndCoastlineMilliseconds = topologyContext.CandidateAdjacencyAndCoastlineValidationMilliseconds,
                territorialTopologyVisualizationMilliseconds = territorialTopologyMilliseconds,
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
        await AtomicWriteAsync(manifestPath,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        await AtomicWriteAsync(checkpointPath, JsonSerializer.Serialize(new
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

        static double EnvelopeDistanceMeters(Coordinate point, Envelope envelope)
        {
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
            return Phase13EarthRadiusMeters * Math.Acos(Math.Clamp(maximumDot, -1.0, 1.0));
        }

        static Phase13GreatCircleSegment[] BuildSphericalBoundarySegments(Geometry geometry)
        {
            var segments = new List<Phase13GreatCircleSegment>();
            foreach (var polygon in EnumeratePolygons(geometry))
            {
                AddRing(polygon.ExteriorRing);
                for (var index = 0; index < polygon.NumInteriorRings; index++)
                    AddRing(polygon.GetInteriorRingN(index));
            }
            return segments.ToArray();

            void AddRing(LineString ring)
            {
                var sequence = ring.CoordinateSequence;
                for (var index = 0; index + 1 < sequence.Count; index++)
                {
                    var start = ToPhase13UnitVector(sequence.GetX(index), sequence.GetY(index));
                    var end = ToPhase13UnitVector(sequence.GetX(index + 1), sequence.GetY(index + 1));
                    var cross = Phase13Cross(start, end);
                    var length = Phase13Norm(cross);
                    if (length <= 1e-15) continue;
                    segments.Add(new Phase13GreatCircleSegment(start, end, cross * (1.0 / length)));
                }
            }
        }

        static (double DistanceMeters, Coordinate Point) NearestPointOnSphericalBoundary(
            Coordinate coordinate, IReadOnlyList<Phase13GreatCircleSegment> segments)
        {
            var point = ToPhase13UnitVector(coordinate.X, coordinate.Y);
            var bestDistanceRadians = double.PositiveInfinity;
            var bestPoint = point;
            foreach (var segment in segments)
            {
                var projection = point - segment.Normal * Phase13Dot(point, segment.Normal);
                var projectionLength = Phase13Norm(projection);
                if (projectionLength > 1e-15)
                {
                    var projected = projection * (1.0 / projectionLength);
                    if (Phase13Dot(point, projected) < 0) projected = projected * -1.0;
                    if (IsOnMinorArc(segment, projected)) Consider(projected);
                }
                Consider(segment.Start);
                Consider(segment.End);
            }
            var lon = Math.Atan2(bestPoint.Y, bestPoint.X) * 180.0 / Math.PI;
            var lat = Math.Asin(Math.Clamp(bestPoint.Z, -1.0, 1.0)) * 180.0 / Math.PI;
            return (bestDistanceRadians * Phase13EarthRadiusMeters, new Coordinate(lon, lat));

            void Consider(Phase13Vector3 candidate)
            {
                var angle = Phase13Angle(point, candidate);
                if (angle < bestDistanceRadians)
                {
                    bestDistanceRadians = angle;
                    bestPoint = candidate;
                }
            }

            static bool IsOnMinorArc(Phase13GreatCircleSegment segment, Phase13Vector3 candidate) =>
                Phase13Dot(Phase13Cross(segment.Start, candidate), segment.Normal) >= -1e-12 &&
                Phase13Dot(Phase13Cross(candidate, segment.End), segment.Normal) >= -1e-12;
        }

        Geometry SafeDifference(Geometry left, Geometry right)
        {
            if (left.IsEmpty) return left.Factory.CreateGeometryCollection();
            if (right.IsEmpty && left.IsValid) return left;
            Exception? lastError = null;
            try
            {
                var result = left.Difference(right);
                if (result.IsValid) return result;
                lastError = new InvalidOperationException("The standard overlay returned an invalid difference geometry.");
            }
            catch (Exception error)
            {
                lastError = error;
            }

            phase13RobustDifferenceFallbackCount++;
            try
            {
                var result = OverlayNGRobust.Overlay(left, right, SpatialFunction.Difference);
                if (result.IsValid) return result;
                lastError = new InvalidOperationException("Robust overlay returned an invalid difference geometry.");
            }
            catch (Exception error)
            {
                lastError = error;
            }

            phase13PrecisionReducedDifferenceFallbackCount++;
            foreach (var scale in new[] { 1e12, 1e10, 1e9 })
            {
                phase13PrecisionReducedDifferenceRetryCount++;
                try
                {
                    var precision = new PrecisionModel(scale);
                    var repairedLeft = GeometryPrecisionReducer.Reduce(GeometryFixer.Fix(left), precision);
                    var repairedRight = GeometryPrecisionReducer.Reduce(GeometryFixer.Fix(right), precision);
                    var result = OverlayNGRobust.Overlay(repairedLeft, repairedRight, SpatialFunction.Difference);
                    if (result.IsValid) return result;
                    lastError = new InvalidOperationException($"Precision-reduced difference returned invalid geometry at scale {scale:G}.");
                }
                catch (Exception error)
                {
                    lastError = error;
                }
            }
            throw new InvalidOperationException(
                "The geometry difference remained invalid after robust noding and three topology-preserving precision retries.", lastError);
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

