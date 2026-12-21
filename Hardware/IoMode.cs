using System.ComponentModel;

namespace CSConfig.Hardware;

/// <summary>Poll or Irq only (default = Poll). Rejects DMA at compile time.</summary>
public readonly record struct PollOrIrq
{
    private readonly byte encoded; // 0 = Poll, 1 = Irq
    private PollOrIrq(byte encoded) => this.encoded = encoded;
    public TransportMode Mode => encoded == 1 ? TransportMode.Irq : TransportMode.Poll;
    public static implicit operator PollOrIrq(Io.PollToken _) => new(0);
    public static implicit operator PollOrIrq(Io.IrqToken _) => new(1);
}

/// <summary>Irq or built-in DMA only (default = Irq, enabling CS1736-safe '= default'). Rejects Poll at compile time.</summary>
public readonly record struct IrqOrDma
{
    private readonly byte encoded; // 0 = Irq, 1 = Dma
    private IrqOrDma(byte encoded) => this.encoded = encoded;
    public TransportMode Mode => encoded == 1 ? TransportMode.Dma : TransportMode.Irq;
    public static implicit operator IrqOrDma(Io.IrqToken _) => new(0);
    public static implicit operator IrqOrDma(Io.InternalDmaToken _) => new(1);
}

/// <summary>Poll, Irq, or built-in master DMA (default = Poll). Rejects external DMA channel tokens at compile time.</summary>
public readonly record struct InternalIo
{
    private readonly TransportMode mode; // default(TransportMode) == Poll (0)
    private InternalIo(TransportMode mode) => this.mode = mode;
    public TransportMode Mode => mode;
    public static implicit operator InternalIo(Io.PollToken _) => new(TransportMode.Poll);
    public static implicit operator InternalIo(Io.IrqToken _) => new(TransportMode.Irq);
    public static implicit operator InternalIo(Io.InternalDmaToken _) => new(TransportMode.Dma);
}

/// <summary>Single-direction Poll, Irq, or external DMA bound to a non-null channel token (default = Poll).</summary>
public readonly record struct IoMode<TDma> where TDma : class
{
    private IoMode(TransportMode mode, TDma? channel) => (Mode, Channel) = (mode, channel);
    public TransportMode Mode { get; }
    public TDma? Channel { get; }

    public static IoMode<TDma> Dma(TDma channel) =>
        new(TransportMode.Dma, channel ?? throw new ArgumentNullException(nameof(channel)));

    public static implicit operator IoMode<TDma>(Io.PollToken _) => new(TransportMode.Poll, null);
    public static implicit operator IoMode<TDma>(Io.IrqToken _) => new(TransportMode.Irq, null);
}

/// <summary>Full-duplex Poll, Irq, or external DMA bound to a non-null (rx, tx) channel pair (default = Poll).</summary>
public readonly record struct DuplexIo<TDma> where TDma : class
{
    private DuplexIo(TransportMode mode, TDma? rx, TDma? tx) => (Mode, Rx, Tx) = (mode, rx, tx);
    public TransportMode Mode { get; }
    public TDma? Rx { get; }
    public TDma? Tx { get; }

    public static DuplexIo<TDma> Dma(TDma rx, TDma tx) => new(
        TransportMode.Dma,
        rx ?? throw new ArgumentNullException(nameof(rx)),
        tx ?? throw new ArgumentNullException(nameof(tx)));

    public static implicit operator DuplexIo<TDma>(Io.PollToken _) => new(TransportMode.Poll, null, null);
    public static implicit operator DuplexIo<TDma>(Io.IrqToken _) => new(TransportMode.Irq, null, null);
}

/// <summary>Unified non-generic transport DSL entry point.</summary>
public static class Io
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct PollToken;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct IrqToken;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct InternalDmaToken;

    public static PollToken Poll => default;
    public static IrqToken Irq => default;

    // Method syntax (not property) because C# forbids overloading a property name with Dma<TDma>(...) methods.
    public static InternalDmaToken Dma() => default;
    public static IoMode<TDma> Dma<TDma>(TDma channel) where TDma : class => IoMode<TDma>.Dma(channel);
    public static DuplexIo<TDma> Dma<TDma>(TDma rx, TDma tx) where TDma : class => DuplexIo<TDma>.Dma(rx, tx);
}
