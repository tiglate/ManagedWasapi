namespace ManagedWasapi.Tests;

internal sealed class TestPcmSource(long length, float sample = .25f, bool canSeek = true) : IPcmSource
{
    private long position;
    internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<long> Sought { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int DisposeCount;

    public int Read(Span<float> destination, int frames)
    {
        int count = (int)Math.Min(frames, length - position);
        destination[..(2 * count)].Fill(sample);
        position += count;
        return count;
    }

    public bool Seek(long frame)
    {
        if (!canSeek) return false;
        position = Math.Min(length, frame);
        Sought.TrySetResult(frame);
        return true;
    }

    public void Dispose()
    {
        Interlocked.Increment(ref DisposeCount);
        Disposed.TrySetResult();
    }
}
