namespace CSConfig.Hardware;

public enum SignalPolarity : byte
{
    ActiveHigh = 0,
    ActiveLow = 1
}

/// <summary>Chip-independent pin + electrical polarity pair for cross-vendor device packages.</summary>
public readonly record struct PinSignal(IPin Pin, SignalPolarity Polarity)
{
    public bool IsActiveLow => Polarity == SignalPolarity.ActiveLow;
}

/// <summary>Strongly typed pin + electrical polarity pair preserving SoC pin type safety.</summary>
public readonly record struct PinSignal<TPin>(TPin Pin, SignalPolarity Polarity)
    where TPin : class, IPin
{
    public bool IsActiveLow => Polarity == SignalPolarity.ActiveLow;

    // Solves lack of C# struct covariance without triggering CS0552 (no interface conversion).
    public static implicit operator PinSignal(PinSignal<TPin> signal) =>
        new(signal.Pin, signal.Polarity);
}

public static class PinSignalExtensions
{
    public static PinSignal<TPin> ActiveLow<TPin>(this TPin pin) where TPin : class, IPin =>
        new(pin ?? throw new ArgumentNullException(nameof(pin)), SignalPolarity.ActiveLow);

    public static PinSignal<TPin> ActiveHigh<TPin>(this TPin pin) where TPin : class, IPin =>
        new(pin ?? throw new ArgumentNullException(nameof(pin)), SignalPolarity.ActiveHigh);
}
