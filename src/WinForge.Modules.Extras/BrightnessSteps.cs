namespace WinForge.Modules.Extras;

// Compose each clamped step in order, even if direction reverses at 0 or 100.
internal readonly record struct BrightnessSteps(int Offset, int Minimum, int Maximum)
{
    internal static BrightnessSteps Empty => new(0, 0, 100);

    internal BrightnessSteps Append(int delta)
    {
        var minimum = Math.Clamp(Minimum + delta, 0, 100);
        var maximum = Math.Clamp(Maximum + delta, 0, 100);
        return new(minimum == maximum ? 0 : Offset + delta, minimum, maximum);
    }

    internal int Apply(int percent) => Math.Clamp(percent + Offset, Minimum, Maximum);
}
