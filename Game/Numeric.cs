namespace AyaHitmarker;

internal static class Numeric
{
    internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
