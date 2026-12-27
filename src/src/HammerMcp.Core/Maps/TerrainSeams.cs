using System.Numerics;

namespace HammerMcp.Core.Maps;

public enum TerrainSeamAnchor { Average, Source, Target }

public sealed record TerrainSewOptions(float BaseTolerance = 0.1f, float MaxMovement = 64f,
    bool SewAlpha = false, TerrainSeamAnchor Anchor = TerrainSeamAnchor.Average, int? SourceSideId = null);

/// <summary>Edge numbers follow the base winding: left column down, bottom row right,
/// right column up, and top row left. Parameters are in those edge directions.</summary>
public sealed record TerrainSeam(int SideA, int SideB, int EdgeA, int EdgeB, bool Partial,
    bool Reversed, float AStart, float AEnd, float BStart, float BEnd, float MaxGap,
    float MaxXGap, float MaxYGap, float MaxZGap, float MaxAlphaGap);

public sealed record TerrainSeamAnalysis(IReadOnlyList<TerrainSeam> Seams)
{
    public float MaxGap => Seams.Count == 0 ? 0 : Seams.Max(s => s.MaxGap);
    public float MaxAlphaGap => Seams.Count == 0 ? 0 : Seams.Max(s => s.MaxAlphaGap);
}

public sealed record TerrainValidationIssue(string Code, int SideId, string Message);

/// <summary>Geometry counts describe the result. New counts compare with the supplied baseline;
/// without a baseline, every invalid triangle is new.</summary>
public sealed record TerrainValidationResult(int DegenerateTriangles, int InvertedTriangles,
    int NewDegenerateTriangles, int NewInvertedTriangles, int RegressedSeams,
    IReadOnlyList<TerrainValidationIssue> Issues)
{
    public bool IsValid => NewDegenerateTriangles == 0 && NewInvertedTriangles == 0 && RegressedSeams == 0;
}

public sealed record TerrainSewResult(IReadOnlyList<TerrainFace> Faces, IReadOnlyList<int> ChangedSideIds,
    int ChangedVertices, float MaxMovement, TerrainSeamAnalysis Before, TerrainSeamAnalysis After,
    TerrainValidationResult Validation);

/// <summary>World-space boundary analysis and atomic sewing. Inputs are never modified.
/// An AABB hierarchy indexes base edges, so unrelated terrain does not require all-pairs testing.</summary>
public static class TerrainSeams
{
    private const double SolveTolerance = 0.0000001;

    /// <summary>Find full and partial collinear base edges, then measure the entire shared
    /// piecewise-linear boundary at the union of both vertex grids. A selection includes its neighbors.</summary>
    public static TerrainSeamAnalysis Analyze(IReadOnlyList<TerrainFace> faces, float baseTolerance = 0.1f,
        IReadOnlyCollection<int>? sideIds = null)
    {
        var index = new EdgeIndex(faces, baseTolerance);
        var selected = sideIds?.ToHashSet();
        return Analyze(index, selected);
    }

    public static IReadOnlyList<int> Neighbors(IReadOnlyList<TerrainFace> faces, int sideId,
        float baseTolerance = 0.1f)
    {
        if (!faces.Any(f => f.SideId == sideId))
            throw new ArgumentException($"Displacement side {sideId} does not exist.", nameof(sideId));
        return Analyze(faces, baseTolerance, [sideId]).Seams
            .Select(s => s.SideA == sideId ? s.SideB : s.SideA).Distinct().Order().ToArray();
    }

    /// <summary>Sew selected boundaries to one common polyline. Shared corners are solved together.
    /// At unequal powers, coarse knots define the representable polyline; hanging fine vertices
    /// follow its interpolation. Source/target anchoring selects the value at common coarse knots.
    /// The operation rejects cap violations, newly invalid triangles, and regressions at any neighbor.</summary>
    public static TerrainSewResult Sew(IReadOnlyList<TerrainFace> faces, IReadOnlyCollection<int> sideIds,
        TerrainSewOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(sideIds);
        options ??= new();
        if (!float.IsFinite(options.MaxMovement) || options.MaxMovement < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxMovement must be finite and nonnegative.");
        if (!Enum.IsDefined(options.Anchor))
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown seam anchor.");
        var index = new EdgeIndex(faces, options.BaseTolerance);
        var selected = sideIds.ToHashSet();
        if (selected.Count < 2)
            throw new ArgumentException("Select at least two displacement sides.", nameof(sideIds));
        if (selected.Except(faces.Select(f => f.SideId)).Any())
            throw new ArgumentException("One or more selected displacement sides do not exist.", nameof(sideIds));
        var source = options.SourceSideId ?? sideIds.First();
        if (!selected.Contains(source))
            throw new ArgumentException("SourceSideId must belong to the selected sides.", nameof(options));

        var before = Analyze(index, null);
        var matches = index.Matches.Where(m => selected.Contains(m.A.Face.SideId) &&
            selected.Contains(m.B.Face.SideId)).ToArray();
        var variables = new List<Vertex>();
        var variableIds = new Dictionary<(int Face, int Point), int>();
        var raw = new List<Equation>();
        SampleRef Reference(Edge edge, float parameter)
        {
            var position = Math.Clamp(parameter, 0, 1) * (edge.Face.Size - 1);
            var nearest = (int)MathF.Round(position);
            if (MathF.Abs(position - nearest) < 0.00002f)
                return new(Id(edge, nearest), -1, 0);
            var low = (int)MathF.Floor(position);
            return new(Id(edge, low), Id(edge, low + 1), position - low);
        }
        int Id(Edge edge, int position)
        {
            var point = edge.PointIndex(position);
            var key = (edge.FaceIndex, point);
            if (variableIds.TryGetValue(key, out var existing)) return existing;
            var id = variables.Count;
            variables.Add(new(edge.FaceIndex, point));
            variableIds.Add(key, id);
            return id;
        }
        foreach (var match in matches)
            foreach (var t in match.SampleParameters())
                raw.Add(new(Reference(match.A, Lerp(match.A0, match.A1, t)),
                    Reference(match.B, Lerp(match.B0, match.B1, t))));

        var union = new UnionFind(variables.Count);
        foreach (var equation in raw)
            if (equation.A.IsVertex && equation.B.IsVertex)
                union.Join(equation.A.Low, equation.B.Low);
        var groups = Enumerable.Range(0, variables.Count).GroupBy(union.Find).ToArray();
        var groupIds = new Dictionary<int, int>();
        var positions = new Vector3[groups.Length];
        var alphas = new float[groups.Length];
        for (var i = 0; i < groups.Length; i++)
        {
            groupIds.Add(groups[i].Key, i);
            var members = groups[i].ToArray();
            var preferred = options.Anchor switch
            {
                TerrainSeamAnchor.Source => members.Where(v => faces[variables[v].Face].SideId == source).ToArray(),
                TerrainSeamAnchor.Target => members.Where(v => faces[variables[v].Face].SideId != source).ToArray(),
                _ => members
            };
            if (preferred.Length == 0) preferred = members;
            double x = 0, y = 0, z = 0, alpha = 0;
            foreach (var member in preferred)
            {
                var vertex = variables[member];
                var point = faces[vertex.Face].Points[vertex.Point];
                x += point.X; y += point.Y; z += point.Z;
                alpha += faces[vertex.Face].Alpha[vertex.Point];
            }
            positions[i] = new((float)(x / preferred.Length), (float)(y / preferred.Length), (float)(z / preferred.Length));
            alphas[i] = (float)(alpha / preferred.Length);
        }
        int Group(int vertex) => groupIds[union.Find(vertex)];
        var movable = new bool[groups.Length];
        var rows = new List<Term[]>();
        foreach (var equation in raw)
        {
            var terms = new Dictionary<int, double>();
            Add(equation.A, 1);
            Add(equation.B, -1);
            var row = terms.Where(t => Math.Abs(t.Value) > 0.000000001)
                .Select(t => new Term(t.Key, t.Value)).ToArray();
            if (row.Length == 0) continue;
            rows.Add(row);
            if (equation.A.IsVertex && !equation.B.IsVertex) movable[Group(equation.A.Low)] = true;
            else if (equation.B.IsVertex && !equation.A.IsVertex) movable[Group(equation.B.Low)] = true;
            else foreach (var term in row) movable[term.Group] = true;

            void Add(SampleRef sample, double sign)
            {
                Accumulate(Group(sample.Low), sign * (1d - sample.Fraction));
                if (!sample.IsVertex) Accumulate(Group(sample.High), sign * sample.Fraction);
            }
            void Accumulate(int group, double coefficient) =>
                terms[group] = terms.GetValueOrDefault(group) + coefficient;
        }
        Solve(rows, movable, positions, alphas, options.SewAlpha);

        var changed = new Dictionary<int, TerrainFace>();
        var changedVertices = 0;
        var maximumMovement = 0f;
        for (var i = 0; i < variables.Count; i++)
        {
            var vertex = variables[i];
            var face = faces[vertex.Face];
            var group = Group(i);
            var movement = Vector3.Distance(face.Points[vertex.Point], positions[group]);
            maximumMovement = MathF.Max(maximumMovement, movement);
            if (movement > options.MaxMovement + 0.00001f)
                throw new InvalidOperationException($"Sew would move side {face.SideId} vertex {vertex.Point} by {movement:G6}, exceeding MaxMovement {options.MaxMovement:G6}.");
            var alpha = options.SewAlpha ? Math.Clamp(alphas[group], 0, 255) : face.Alpha[vertex.Point];
            if (movement <= 0.000001f && MathF.Abs(alpha - face.Alpha[vertex.Point]) <= 0.000001f) continue;
            if (!changed.TryGetValue(vertex.Face, out var edited))
            {
                edited = face with { Points = (Vector3[])face.Points.Clone(), Alpha = (float[])face.Alpha.Clone() };
                changed.Add(vertex.Face, edited);
            }
            edited.Points[vertex.Point] = positions[group];
            edited.Alpha[vertex.Point] = alpha;
            changedVertices++;
        }
        var resultFaces = faces.Select((face, i) => changed.GetValueOrDefault(i) ?? face).ToArray();
        var after = Analyze(resultFaces, options.BaseTolerance);
        var validation = ValidateInternal(resultFaces, faces, before, after);
        if (!validation.IsValid)
            throw new InvalidOperationException("Sew rejected: " + string.Join(" ", validation.Issues.Take(8).Select(i => i.Message)));
        var numericTolerance = CoordinateTolerance(resultFaces);
        if (after.Seams.Any(s => selected.Contains(s.SideA) && selected.Contains(s.SideB) &&
            (s.MaxGap > numericTolerance || options.SewAlpha && s.MaxAlphaGap > 0.001f)))
            throw new InvalidOperationException("Sew constraints did not converge to a crack-free boundary.");
        return new(resultFaces, changed.Values.Select(f => f.SideId).Order().ToArray(), changedVertices,
            maximumMovement, before, after, validation);
    }

    /// <summary>Check every affected triangle and potentially changed seam in an otherwise fixed native grid.
    /// The broad phase uses the same base endpoints and tolerance as EdgeIndex. For a changed base or
    /// power, validate the entire document. Untouched issues elsewhere are not counted in the local report.</summary>
    internal static TerrainValidationResult ValidateAffected(IReadOnlyDictionary<int, TerrainFace> before,
        IReadOnlyDictionary<int, TerrainFace> edits, out int checkedFaces)
    {
        const float tolerance = .1f;
        var scope = edits.Keys.ToHashSet();
        var boundary = new List<(Vector3 Lo, Vector3 Hi)>();
        foreach (var (id, face) in edits)
        {
            if (!before.TryGetValue(id, out var old) || face.SideId != id || old.BrushId != face.BrushId)
                throw new InvalidDataException("Affected grid IDs do not match the baseline.");
            if (old.Power != face.Power || !old.Base.AsSpan().SequenceEqual(face.Base))
            {
                checkedFaces = before.Count;
                return Validate(before.Values.Select(f => edits.GetValueOrDefault(f.SideId, f)).ToArray(), before.Values.ToArray());
            }
            if (face.Points.Length != old.Points.Length || face.Alpha.Length != old.Alpha.Length)
                throw new InvalidDataException("Incomplete affected grid.");
            for (int k = 0; k < 4; k++)
            {
                var edge = new Edge(old, 0, k);
                for (int j = 0; j < old.Size; j++)
                {
                    int i = edge.PointIndex(j);
                    if (face.Points[i] == old.Points[i] && face.Alpha[i] == old.Alpha[i]) continue;
                    boundary.Add((edge.Min - new Vector3(tolerance), edge.Max + new Vector3(tolerance)));
                    break;
                }
            }
        }
        if (boundary.Count != 0)
            foreach (var f in before.Values)
            {
                if (scope.Contains(f.SideId)) continue;
                // A face box contains all four edge boxes. Include an extra tolerance
                // for floating point rounding in either direction of the pair query.
                var p = f.Base;
                var n = f.Size;
                var lo = Vector3.Min(Vector3.Min(p[0], p[n - 1]), Vector3.Min(p[^n], p[^1])) - new Vector3(tolerance);
                var hi = Vector3.Max(Vector3.Max(p[0], p[n - 1]), Vector3.Max(p[^n], p[^1])) + new Vector3(tolerance);
                foreach (var box in boundary)
                    if (lo.X <= box.Hi.X && lo.Y <= box.Hi.Y && lo.Z <= box.Hi.Z &&
                        hi.X >= box.Lo.X && hi.Y >= box.Lo.Y && hi.Z >= box.Lo.Z)
                    {
                        scope.Add(f.SideId);
                        break;
                    }
            }
        checkedFaces = scope.Count;
        var original = scope.Select(id => before[id]).ToArray();
        return Validate(original.Select(f => edits.GetValueOrDefault(f.SideId, f)).ToArray(), original, tolerance);
    }

    public static TerrainValidationResult Validate(IReadOnlyList<TerrainFace> faces,
        IReadOnlyList<TerrainFace>? before = null, float baseTolerance = 0.1f)
    {
        var afterAnalysis = Analyze(faces, baseTolerance);
        var beforeAnalysis = before is null ? null : Analyze(before, baseTolerance);
        return ValidateInternal(faces, before, beforeAnalysis, afterAnalysis);
    }

    private static TerrainValidationResult ValidateInternal(IReadOnlyList<TerrainFace> faces,
        IReadOnlyList<TerrainFace>? before, TerrainSeamAnalysis? beforeAnalysis,
        TerrainSeamAnalysis afterAnalysis)
    {
        var baseline = before?.ToDictionary(f => f.SideId);
        var issues = new List<TerrainValidationIssue>();
        var degenerate = 0;
        var inverted = 0;
        var newDegenerate = 0;
        var newInverted = 0;
        foreach (var face in faces)
        {
            var size = face.Size;
            var old = baseline?.GetValueOrDefault(face.SideId);
            for (var row = 0; row < size - 1; row++)
                for (var col = 0; col < size - 1; col++)
                {
                    var a = row * size + col;
                    var b = a + 1;
                    var c = a + size;
                    var d = c + 1;
                    // Source displacement cells alternate their diagonal in a checkerboard.
                    if (((row + col) & 1) == 0) { Check(a, c, d); Check(a, d, b); }
                    else { Check(a, c, b); Check(b, c, d); }
                }
            void Check(int a, int b, int c)
            {
                var kind = TriangleKind(face, a, b, c);
                var oldKind = old is not null && old.Power == face.Power ? TriangleKind(old, a, b, c) : 0;
                if (kind == 1)
                {
                    degenerate++;
                    if (oldKind != 1)
                    {
                        newDegenerate++;
                        issues.Add(new("degenerate_triangle", face.SideId, $"Side {face.SideId} has a new degenerate triangle at vertices {a},{b},{c}."));
                    }
                }
                if (kind == 2)
                {
                    inverted++;
                    if (oldKind != 2)
                    {
                        newInverted++;
                        issues.Add(new("inverted_triangle", face.SideId, $"Side {face.SideId} has a new inverted triangle at vertices {a},{b},{c}."));
                    }
                }
            }
        }
        var regressed = 0;
        if (beforeAnalysis is not null)
        {
            var previous = beforeAnalysis.Seams.ToDictionary(SeamKey);
            var current = faces.ToDictionary(f => f.SideId);
            var gapTolerance = CoordinateTolerance(faces);
            foreach (var seam in afterAnalysis.Seams)
            {
                if (!previous.TryGetValue(SeamKey(seam), out var old)) continue;
                var afterMatch = new Match(new(current[seam.SideA], 0, seam.EdgeA), new(current[seam.SideB], 0, seam.EdgeB),
                    seam.AStart, seam.AEnd, seam.BStart, seam.BEnd, seam.Partial);
                var beforeMatch = new Match(new(baseline![old.SideA], 0, old.EdgeA), new(baseline[old.SideB], 0, old.EdgeB),
                    old.AStart, old.AEnd, old.BStart, old.BEnd, old.Partial);
                if (!HasRegression(afterMatch, beforeMatch, gapTolerance)) continue;
                regressed++;
                issues.Add(new("regressed_seam", seam.SideA,
                    $"Seam {seam.SideA}/{seam.SideB} has an increased local XYZ or alpha gap (maximum XYZ {old.MaxGap:G6} to {seam.MaxGap:G6}; alpha {old.MaxAlphaGap:G6} to {seam.MaxAlphaGap:G6})."));
            }
        }
        return new(degenerate, inverted, newDegenerate, newInverted, regressed, issues);
    }

    private static bool HasRegression(Match after, Match before, float tolerance)
    {
        var samples = after.SampleParameters().Concat(before.SampleParameters()).Distinct().Order().ToArray();
        var previousNew = Gap(after, samples[0]);
        var previousOld = Gap(before, samples[0]);
        if (Worse(previousNew, previousOld)) return true;
        for (var i = 1; i < samples.Length; i++)
        {
            var nextNew = Gap(after, samples[i]);
            var nextOld = Gap(before, samples[i]);
            if (Worse(nextNew, nextOld) || PositionRegression(previousNew.Position, nextNew.Position,
                previousOld.Position, nextOld.Position, tolerance) ||
                AlphaRegression(previousNew.Alpha, nextNew.Alpha, previousOld.Alpha, nextOld.Alpha)) return true;
            previousNew = nextNew;
            previousOld = nextOld;
        }
        return false;

        bool Worse(GapValue current, GapValue old) => current.Position.Length() > old.Position.Length() + tolerance ||
            Math.Abs(current.Alpha) > Math.Abs(old.Alpha) + 0.001;
        static GapValue Gap(Match match, float t)
        {
            var a = match.A.Sample(Lerp(match.A0, match.A1, t));
            var b = match.B.Sample(Lerp(match.B0, match.B1, t));
            return new(a.Point - b.Point, a.Alpha - b.Alpha);
        }
    }

    private static bool AlphaRegression(double start, double end, double oldStart, double oldEnd)
    {
        // The difference between two absolute linear functions has extrema only at their
        // endpoints and zero crossings. Endpoints were already tested by the caller.
        var delta = end - start;
        var oldDelta = oldEnd - oldStart;
        return AtZero(start, delta) || AtZero(oldStart, oldDelta);
        bool AtZero(double value, double step)
        {
            if (Math.Abs(step) < 1e-14) return false;
            var t = -value / step;
            return t > 0 && t < 1 && Math.Abs(start + delta * t) > Math.Abs(oldStart + oldDelta * t) + 0.001;
        }
    }

    private static bool PositionRegression(Vector3 start, Vector3 end, Vector3 oldStart, Vector3 oldEnd,
        double tolerance)
    {
        var current = SquaredGap(start, end);
        var previous = SquaredGap(oldStart, oldEnd);
        var difference = new Quadratic(current.A - previous.A, current.B - previous.B, current.C - previous.C);
        return Search(0, 1, 0);

        bool Search(double low, double high, int depth)
        {
            var maximum = difference.Extremum(low, high, true);
            var minimumOld = previous.Extremum(low, high, false);
            // This upper bound proves that no unsampled point exceeds the allowed norm
            // increase. Unlike knot-only checks, it covers an old crack crossing zero.
            if (maximum.Value <= 2 * tolerance * Math.Sqrt(Math.Max(0, minimumOld.Value)) + tolerance * tolerance + 1e-12)
                return false;
            var middle = (low + high) * 0.5;
            if (Worse(maximum.At) || Worse(minimumOld.At) || Worse(middle)) return true;
            // At this depth the parameter interval is below float vertex precision. Reject
            // an unresolved bound conservatively rather than accepting a possible new crack.
            if (depth >= 24) return true;
            return Search(low, middle, depth + 1) || Search(middle, high, depth + 1);
        }
        bool Worse(double t) => Math.Sqrt(Math.Max(0, current.At(t))) > Math.Sqrt(Math.Max(0, previous.At(t))) + tolerance + 1e-10;
        static Quadratic SquaredGap(Vector3 a, Vector3 b)
        {
            var dx = (double)b.X - a.X;
            var dy = (double)b.Y - a.Y;
            var dz = (double)b.Z - a.Z;
            return new(dx * dx + dy * dy + dz * dz, 2 * (a.X * dx + a.Y * dy + a.Z * dz),
                (double)a.X * a.X + (double)a.Y * a.Y + (double)a.Z * a.Z);
        }
    }

    private readonly record struct GapValue(Vector3 Position, double Alpha);
    private readonly record struct Quadratic(double A, double B, double C)
    {
        public double At(double t) => (A * t + B) * t + C;
        public (double Value, double At) Extremum(double low, double high, bool maximum)
        {
            var left = At(low);
            var right = At(high);
            var best = maximum == (left >= right) ? (left, low) : (right, high);
            if (maximum ? A >= 0 : A <= 0) return best;
            var critical = -B / (2 * A);
            if (critical <= low || critical >= high) return best;
            var value = At(critical);
            return maximum == (value > best.Item1) ? (value, critical) : best;
        }
    }

    private static int TriangleKind(TerrainFace face, int a, int b, int c)
    {
        var basis = Vector3.Cross(face.Base[b] - face.Base[a], face.Base[c] - face.Base[a]);
        var actual = Vector3.Cross(face.Points[b] - face.Points[a], face.Points[c] - face.Points[a]);
        var scale = basis.Length();
        if (actual.Length() <= MathF.Max(0.000001f, scale * 0.000001f)) return 1;
        return Vector3.Dot(actual, basis) <= 0 ? 2 : 0;
    }

    private static (int, int, int, int) SeamKey(TerrainSeam seam) =>
        (seam.SideA, seam.SideB, seam.EdgeA, seam.EdgeB);

    private static void Solve(List<Term[]> rows, bool[] movable, Vector3[] positions, float[] alphas, bool alpha)
    {
        if (rows.Count == 0) return;
        var x = positions.Select(p => (double)p.X).ToArray();
        var y = positions.Select(p => (double)p.Y).ToArray();
        var z = positions.Select(p => (double)p.Z).ToArray();
        var a = alphas.Select(value => (double)value).ToArray();
        double remainingGap = 0, remainingAlpha = 0;
        // Aligned power grids reduce to independent hanging-node assignments. The same sparse
        // projection also handles partial endpoints inside a coarse segment and corner cycles.
        for (var iteration = 0; iteration < 8192; iteration++)
        {
            foreach (var row in rows)
            {
                double residualX = 0, residualY = 0, residualZ = 0, alphaResidual = 0, denominator = 0;
                foreach (var term in row)
                {
                    residualX += x[term.Group] * term.Coefficient;
                    residualY += y[term.Group] * term.Coefficient;
                    residualZ += z[term.Group] * term.Coefficient;
                    if (alpha) alphaResidual += a[term.Group] * term.Coefficient;
                    if (movable[term.Group]) denominator += term.Coefficient * term.Coefficient;
                }
                if (denominator < 0.0000001f)
                {
                    // A non-dyadic partial overlap can couple only coarse knots.
                    foreach (var term in row) movable[term.Group] = true;
                    denominator = row.Sum(t => t.Coefficient * t.Coefficient);
                }
                foreach (var term in row)
                {
                    if (!movable[term.Group]) continue;
                    var factor = term.Coefficient / denominator;
                    x[term.Group] -= residualX * factor;
                    y[term.Group] -= residualY * factor;
                    z[term.Group] -= residualZ * factor;
                    if (alpha) a[term.Group] -= alphaResidual * factor;
                }
            }
            var maximum = 0d;
            var maximumAlpha = 0d;
            foreach (var row in rows)
            {
                double residualX = 0, residualY = 0, residualZ = 0, alphaResidual = 0;
                foreach (var term in row)
                {
                    residualX += x[term.Group] * term.Coefficient;
                    residualY += y[term.Group] * term.Coefficient;
                    residualZ += z[term.Group] * term.Coefficient;
                    if (alpha) alphaResidual += a[term.Group] * term.Coefficient;
                }
                maximum = Math.Max(maximum, Math.Sqrt(residualX * residualX + residualY * residualY + residualZ * residualZ));
                maximumAlpha = Math.Max(maximumAlpha, Math.Abs(alphaResidual));
            }
            remainingGap = maximum;
            remainingAlpha = maximumAlpha;
            if (maximum >= SolveTolerance || maximumAlpha >= SolveTolerance) continue;
            for (var i = 0; i < positions.Length; i++)
            {
                positions[i] = new((float)x[i], (float)y[i], (float)z[i]);
                if (alpha) alphas[i] = (float)a[i];
            }
            return;
        }
        throw new InvalidOperationException($"Sew constraints did not converge (XYZ residual {remainingGap:G6}, alpha {remainingAlpha:G6}); no terrain was changed.");
    }

    private static TerrainSeamAnalysis Analyze(EdgeIndex index, HashSet<int>? selected)
    {
        var seams = new List<TerrainSeam>();
        foreach (var match in index.Matches)
        {
            if (selected is not null && !selected.Contains(match.A.Face.SideId) && !selected.Contains(match.B.Face.SideId)) continue;
            var gap = Vector3.Zero;
            var maximum = 0f;
            var alpha = 0f;
            foreach (var t in match.SampleParameters())
            {
                var a = match.A.Sample(Lerp(match.A0, match.A1, t));
                var b = match.B.Sample(Lerp(match.B0, match.B1, t));
                var delta = Vector3.Abs(a.Point - b.Point);
                gap = Vector3.Max(gap, delta);
                maximum = MathF.Max(maximum, delta.Length());
                alpha = MathF.Max(alpha, MathF.Abs(a.Alpha - b.Alpha));
            }
            seams.Add(new(match.A.Face.SideId, match.B.Face.SideId, match.A.Number, match.B.Number,
                match.Partial, match.B1 < match.B0, match.A0, match.A1, match.B0, match.B1,
                maximum, gap.X, gap.Y, gap.Z, alpha));
        }
        return new(seams.OrderBy(s => s.SideA).ThenBy(s => s.SideB).ThenBy(s => s.EdgeA).ThenBy(s => s.EdgeB).ToArray());
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float CoordinateTolerance(IReadOnlyList<TerrainFace> faces)
    {
        var maximum = 1f;
        foreach (var face in faces)
            foreach (var point in face.Points)
                maximum = MathF.Max(maximum, MathF.Max(MathF.Abs(point.X), MathF.Max(MathF.Abs(point.Y), MathF.Abs(point.Z))));
        // Two to three float ULPs at map limits, at least a thousandth of a Hammer unit.
        return MathF.Max(0.001f, maximum * 0.0000002f);
    }
    private readonly record struct Vertex(int Face, int Point);
    private readonly record struct Term(int Group, double Coefficient);
    private readonly record struct SampleRef(int Low, int High, float Fraction) { public bool IsVertex => High < 0; }
    private readonly record struct Equation(SampleRef A, SampleRef B);

    private sealed class UnionFind(int count)
    {
        private readonly int[] parent = Enumerable.Range(0, count).ToArray();
        private readonly byte[] rank = new byte[count];
        public int Find(int item)
        {
            var root = item;
            while (parent[root] != root) root = parent[root];
            while (parent[item] != item) { var next = parent[item]; parent[item] = root; item = next; }
            return root;
        }
        public void Join(int a, int b)
        {
            a = Find(a); b = Find(b);
            if (a == b) return;
            if (rank[a] < rank[b]) (a, b) = (b, a);
            parent[b] = a;
            if (rank[a] == rank[b]) rank[a]++;
        }
    }

    private sealed class Edge(TerrainFace face, int faceIndex, int number)
    {
        public TerrainFace Face { get; } = face;
        public int FaceIndex { get; } = faceIndex;
        public int Number { get; } = number;
        public Vector3 Start => Face.Base[PointIndex(0)];
        public Vector3 End => Face.Base[PointIndex(Face.Size - 1)];
        public Vector3 Min => Vector3.Min(Start, End);
        public Vector3 Max => Vector3.Max(Start, End);
        public int PointIndex(int position) => Number switch
        {
            0 => position * Face.Size,
            1 => (Face.Size - 1) * Face.Size + position,
            2 => (Face.Size - 1 - position) * Face.Size + Face.Size - 1,
            _ => Face.Size - 1 - position
        };
        public (Vector3 Point, float Alpha) Sample(float t)
        {
            var position = Math.Clamp(t, 0, 1) * (Face.Size - 1);
            var low = (int)MathF.Floor(position);
            var high = Math.Min(low + 1, Face.Size - 1);
            var fraction = position - low;
            var a = PointIndex(low);
            var b = PointIndex(high);
            return (Vector3.Lerp(Face.Points[a], Face.Points[b], fraction), Lerp(Face.Alpha[a], Face.Alpha[b], fraction));
        }
    }

    private sealed record Match(Edge A, Edge B, float A0, float A1, float B0, float B1, bool Partial)
    {
        public IReadOnlyList<float> SampleParameters()
        {
            var samples = new List<float> { 0, 1 };
            Add(A, A0, A1);
            Add(B, B0, B1);
            samples.Sort();
            var unique = new List<float>(samples.Count);
            foreach (var value in samples)
                if (unique.Count == 0 || value - unique[^1] > 0.000001f) unique.Add(value);
            return unique;
            void Add(Edge edge, float start, float end)
            {
                for (var i = 0; i < edge.Face.Size; i++)
                {
                    var t = (i / (float)(edge.Face.Size - 1) - start) / (end - start);
                    if (t > 0 && t < 1) samples.Add(t);
                }
            }
        }
    }

    private sealed class EdgeIndex
    {
        private readonly Edge[] edges;
        private readonly int[] order;
        private readonly List<Node> nodes = [];
        private readonly float tolerance;
        public List<Match> Matches { get; } = [];

        public EdgeIndex(IReadOnlyList<TerrainFace> faces, float tolerance)
        {
            ArgumentNullException.ThrowIfNull(faces);
            if (!float.IsFinite(tolerance) || tolerance <= 0 || tolerance > 16)
                throw new ArgumentOutOfRangeException(nameof(tolerance), "Base tolerance must be finite and in (0,16].");
            this.tolerance = tolerance;
            var ids = new HashSet<int>();
            foreach (var face in faces)
            {
                ArgumentNullException.ThrowIfNull(face);
                if (!ids.Add(face.SideId)) throw new ArgumentException($"Duplicate displacement side id {face.SideId}.", nameof(faces));
                if (face.Power is < 2 or > 4) throw new ArgumentException($"Side {face.SideId} has unsupported displacement power {face.Power}.", nameof(faces));
                var count = face.Size * face.Size;
                if (face.Base is null || face.Points is null || face.Alpha is null || face.Base.Length != count || face.Points.Length != count || face.Alpha.Length != count)
                    throw new ArgumentException($"Side {face.SideId} has an incomplete vertex grid.", nameof(faces));
                if (face.Base.Any(p => !Finite(p)) || face.Points.Any(p => !Finite(p)) || face.Alpha.Any(a => !float.IsFinite(a) || a < 0 || a > 255))
                    throw new ArgumentException($"Side {face.SideId} contains invalid coordinates or alpha.", nameof(faces));
            }
            edges = faces.SelectMany((face, i) => Enumerable.Range(0, 4).Select(n => new Edge(face, i, n))).ToArray();
            order = Enumerable.Range(0, edges.Length).ToArray();
            if (edges.Length == 0) return;
            Build(0, edges.Length);
            for (var i = 0; i < edges.Length; i++) Query(0, i);
        }

        private static bool Finite(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);
        private int Build(int start, int count)
        {
            var minimum = new Vector3(float.PositiveInfinity);
            var maximum = new Vector3(float.NegativeInfinity);
            var centroidMin = minimum;
            var centroidMax = maximum;
            for (var i = start; i < start + count; i++)
            {
                var edge = edges[order[i]];
                minimum = Vector3.Min(minimum, edge.Min);
                maximum = Vector3.Max(maximum, edge.Max);
                var centroid = (edge.Start + edge.End) * 0.5f;
                centroidMin = Vector3.Min(centroidMin, centroid);
                centroidMax = Vector3.Max(centroidMax, centroid);
            }
            var nodeId = nodes.Count;
            nodes.Add(new(minimum, maximum, start, count, -1, -1));
            if (count <= 12) return nodeId;
            var extent = centroidMax - centroidMin;
            var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
            Array.Sort(order, start, count, Comparer<int>.Create((a, b) =>
                Coordinate(edges[a].Start + edges[a].End, axis).CompareTo(Coordinate(edges[b].Start + edges[b].End, axis))));
            var half = count / 2;
            var left = Build(start, half);
            var right = Build(start + half, count - half);
            nodes[nodeId] = new(minimum, maximum, start, count, left, right);
            return nodeId;
        }

        private void Query(int nodeId, int edgeId)
        {
            var node = nodes[nodeId];
            var edge = edges[edgeId];
            if (!Intersects(edge.Min - new Vector3(tolerance), edge.Max + new Vector3(tolerance), node.Min, node.Max)) return;
            if (node.Left >= 0) { Query(node.Left, edgeId); Query(node.Right, edgeId); return; }
            for (var i = node.Start; i < node.Start + node.Count; i++)
            {
                var otherId = order[i];
                if (otherId <= edgeId || edges[otherId].FaceIndex == edge.FaceIndex) continue;
                var other = edges[otherId];
                if (!Intersects(edge.Min - new Vector3(tolerance), edge.Max + new Vector3(tolerance), other.Min, other.Max)) continue;
                if (edge.Face.SideId < other.Face.SideId) TryMatch(edge, other);
                else TryMatch(other, edge);
            }
        }

        private void TryMatch(Edge a, Edge b)
        {
            var direction = a.End - a.Start;
            var length = direction.Length();
            var bDirection = b.End - b.Start;
            var bLength = bDirection.Length();
            if (length <= tolerance || bLength <= tolerance) return;
            var unit = direction / length;
            var startProjection = Vector3.Dot(b.Start - a.Start, unit);
            var endProjection = Vector3.Dot(b.End - a.Start, unit);
            if (Vector3.Distance(b.Start, a.Start + unit * startProjection) > tolerance ||
                Vector3.Distance(b.End, a.Start + unit * endProjection) > tolerance) return;
            var start = MathF.Max(0, MathF.Min(startProjection, endProjection));
            var end = MathF.Min(length, MathF.Max(startProjection, endProjection));
            if (end - start <= tolerance) return;
            var a0 = start / length;
            var a1 = end / length;
            var bLengthSquared = bDirection.LengthSquared();
            var b0 = Math.Clamp(Vector3.Dot(a.Start + unit * start - b.Start, bDirection) / bLengthSquared, 0, 1);
            var b1 = Math.Clamp(Vector3.Dot(a.Start + unit * end - b.Start, bDirection) / bLengthSquared, 0, 1);
            if (MathF.Abs(b1 - b0) * bLength <= tolerance) return;
            var partial = start > tolerance || length - end > tolerance ||
                MathF.Min(b0, b1) * bLength > tolerance || (1 - MathF.Max(b0, b1)) * bLength > tolerance;
            Matches.Add(new(a, b, a0, a1, b0, b1, partial));
        }

        private static float Coordinate(Vector3 point, int axis) => axis == 0 ? point.X : axis == 1 ? point.Y : point.Z;
        private static bool Intersects(Vector3 aMin, Vector3 aMax, Vector3 bMin, Vector3 bMax) =>
            aMin.X <= bMax.X && aMax.X >= bMin.X && aMin.Y <= bMax.Y && aMax.Y >= bMin.Y && aMin.Z <= bMax.Z && aMax.Z >= bMin.Z;
        private sealed record Node(Vector3 Min, Vector3 Max, int Start, int Count, int Left, int Right);
    }
}
