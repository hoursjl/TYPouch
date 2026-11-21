namespace TYPouch.FlyingMouse;

public enum GestureDirection { None, Left, Right }
public readonly record struct GesturePoint(double X, double Y, long Milliseconds = 0);
public sealed record GestureResult(GestureDirection Direction, string Reason, double Confidence = 0);
public sealed record GestureTemplate(GesturePoint[] Points)
{
    public static GestureTemplate Record(IReadOnlyList<GesturePoint> points)
    {
        if (!GestureGeometry.IsUsable(points) || GestureGeometry.Length(points) < 80 ||
            GestureGeometry.Turn(points).Absolute < 1.5)
            throw new ArgumentException("轨迹过短或接近普通直线拖动，请画出明显弯曲的一笔。");
        return new(GestureGeometry.Normalize(points));
    }
}

public sealed class GestureRecognizer(GestureTemplate[]? left = null, GestureTemplate[]? right = null)
{
    private readonly GestureTemplate[] _left = (left ?? []).Take(3).ToArray();
    private readonly GestureTemplate[] _right = (right ?? []).Take(3).ToArray();

    public GestureResult Recognize(IReadOnlyList<GesturePoint> points)
    {
        if (!GestureGeometry.IsUsable(points)) return new(GestureDirection.None, "轨迹过短或坐标无效");
        var length = GestureGeometry.Length(points);
        if (length < 80) return new(GestureDirection.None, "轨迹过短");
        var normalized = GestureGeometry.Normalize(points);
        double leftScore = Score(_left, normalized), rightScore = Score(_right, normalized);
        var natural = RecognizeSpiral(points, length);
        if (_left.Length == 0 && natural == GestureDirection.Left) leftScore = .92;
        if (_right.Length == 0 && natural == GestureDirection.Right) rightScore = .92;
        if (Math.Max(leftScore, rightScore) < .72) return new(GestureDirection.None, "未匹配螺旋或已录制手势");
        if (Math.Abs(leftScore - rightScore) < .09) return new(GestureDirection.None, "左右手势过于相似，请重新录制");
        return new(leftScore > rightScore ? GestureDirection.Left : GestureDirection.Right, "已识别", Math.Max(leftScore, rightScore));
    }

    public static bool AreAmbiguous(GestureTemplate left, GestureTemplate right) =>
        Similarity(left.Points, right.Points) >= .72;

    private static double Score(GestureTemplate[] templates, GesturePoint[] points) =>
        templates.Length == 0 ? 0 : templates.Max(t => Similarity(t.Points, points));

    private static double Similarity(GesturePoint[] a, GesturePoint[] b)
    {
        if (a.Length != 64 || b.Length != 64 || a.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) return 0;
        double best = double.MaxValue;
        // Small rotation tolerance preserves the distinction between mirrored gestures.
        foreach (var angle in new[] { -.26, 0, .26 })
        {
            var costs = new double[65, 65];
            for (int i = 0; i <= 64; i++) for (int j = 0; j <= 64; j++) costs[i, j] = double.PositiveInfinity;
            costs[0, 0] = 0;
            for (int i = 1; i <= 64; i++)
                for (int j = Math.Max(1, i - 10); j <= Math.Min(64, i + 10); j++)
                {
                    var p = a[i - 1];
                    var rotated = new GesturePoint(p.X * Math.Cos(angle) - p.Y * Math.Sin(angle), p.X * Math.Sin(angle) + p.Y * Math.Cos(angle));
                    costs[i, j] = GestureGeometry.Distance(rotated, b[j - 1]) +
                        Math.Min(costs[i - 1, j - 1], Math.Min(costs[i - 1, j], costs[i, j - 1]));
                }
            best = Math.Min(best, costs[64, 64] / 64);
        }
        return Math.Clamp(1 - best * 2.5, 0, 1);
    }

    private static GestureDirection RecognizeSpiral(IReadOnlyList<GesturePoint> points, double length)
    {
        var first = points[0]; var last = points[^1];
        double width = points.Max(p => p.X) - points.Min(p => p.X), height = points.Max(p => p.Y) - points.Min(p => p.Y);
        var turn = GestureGeometry.Turn(GestureGeometry.Resample(points));
        double exit = GestureGeometry.Distance(first, last);
        if (Math.Abs(turn.Signed) < 4.0 || turn.Absolute > Math.Abs(turn.Signed) * 1.65 ||
            height < width * .13 || width < height * .13 || exit < length * .09 ||
            Math.Abs(last.X - first.X) < width * .25 || Math.Abs(last.X - first.X) < exit * .5)
            return GestureDirection.None;
        int third = points.Count / 3;
        double inner = points.Take(third).Average(p => GestureGeometry.Distance(first, p));
        double outer = points.Skip(points.Count - third).Average(p => GestureGeometry.Distance(first, p));
        if (outer < inner * 1.35) return GestureDirection.None;
        return last.X < first.X ? GestureDirection.Left : GestureDirection.Right;
    }
}

internal static class GestureGeometry
{
    internal static double Distance(GesturePoint a, GesturePoint b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
    internal static double Length(IReadOnlyList<GesturePoint> points) => Enumerable.Range(1, Math.Max(0, points.Count - 1)).Sum(i => Distance(points[i - 1], points[i]));
    internal static bool IsUsable(IReadOnlyList<GesturePoint> p) => p.Count is >= 8 and <= 4096 &&
        p.All(x => double.IsFinite(x.X) && double.IsFinite(x.Y) && Math.Abs(x.X) < 1e7 && Math.Abs(x.Y) < 1e7) &&
        Math.Max(p.Max(x => x.X) - p.Min(x => x.X), p.Max(x => x.Y) - p.Min(x => x.Y)) >= 32;

    internal static (double Signed, double Absolute) Turn(IReadOnlyList<GesturePoint> p)
    {
        double signed = 0, absolute = 0;
        for (int i = 2; i < p.Count; i++)
        {
            if (Distance(p[i - 2], p[i - 1]) < .1 || Distance(p[i - 1], p[i]) < .1) continue;
            var a = Math.Atan2(p[i - 1].Y - p[i - 2].Y, p[i - 1].X - p[i - 2].X);
            var b = Math.Atan2(p[i].Y - p[i - 1].Y, p[i].X - p[i - 1].X);
            var d = Math.Atan2(Math.Sin(b - a), Math.Cos(b - a));
            signed += d; absolute += Math.Abs(d);
        }
        return (signed, absolute);
    }

    internal static GesturePoint[] Normalize(IReadOnlyList<GesturePoint> p)
    {
        var sampled = Resample(p);
        double x = sampled.Average(q => q.X), y = sampled.Average(q => q.Y);
        double scale = Math.Max(p.Max(q => q.X) - p.Min(q => q.X), p.Max(q => q.Y) - p.Min(q => q.Y));
        return sampled.Select(q => new GesturePoint((q.X - x) / scale, (q.Y - y) / scale)).ToArray();
    }

    internal static GesturePoint[] Resample(IReadOnlyList<GesturePoint> p)
    {
        double total = Length(p), walked = 0; int segment = 1;
        var result = new GesturePoint[64]; result[0] = p[0]; result[^1] = p[^1];
        for (int i = 1; i < 63; i++)
        {
            var target = total * i / 63;
            while (segment < p.Count - 1 && walked + Distance(p[segment - 1], p[segment]) < target)
                walked += Distance(p[segment - 1], p[segment++]);
            var a = p[segment - 1]; var b = p[segment];
            double d = Distance(a, b), t = d > 0 ? (target - walked) / d : 0;
            result[i] = new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        }
        return result;
    }
}
