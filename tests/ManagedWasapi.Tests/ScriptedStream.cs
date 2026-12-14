using System.Runtime.InteropServices;

namespace ManagedWasapi.Tests;

internal sealed class ScriptedStream(WaitHandle ready, uint capacity = 64) : IWasapiStream
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private readonly nint memory = Marshal.AllocHGlobal(checked((int)capacity * 8));
    internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Action<float[], bool>? Released;
    internal Action? Starting;
    internal volatile bool LoseDevice;
    internal volatile uint Queued;
    internal int Acquired;
    internal int Releases;
    internal int Resets;
    internal int Starts;
    internal int Stops;
    internal int Owner = Environment.CurrentManagedThreadId;
    internal int DisposedOn;

    public uint Capacity => capacity;
    public uint Padding => LoseDevice ? throw new WasapiException("read test padding", unchecked((int)0x88890004)) : Queued;

    internal void Signal() => ((EventWaitHandle)ready).Set();

    public nint Acquire(uint frames)
    {
        Acquired++;
        for (int i = 0; i < frames * 2; i++) Marshal.WriteInt32(memory, i * 4, BitConverter.SingleToInt32Bits(1));
        return memory;
    }

    public void Release(uint frames, bool silent)
    {
        Releases++;
        float[] samples = new float[frames * 2];
        Marshal.Copy(memory, samples, 0, samples.Length);
        Released?.Invoke(samples, silent);
    }

    public void Start()
    {
        Starting?.Invoke();
        Starts++;
        Started.TrySetResult();
    }

    public void Stop() => Stops++;
    public void Reset() => Resets++;

    public void Dispose()
    {
        DisposedOn = Environment.CurrentManagedThreadId;
        Marshal.FreeHGlobal(memory);
        Closed.TrySetResult();
    }
}
