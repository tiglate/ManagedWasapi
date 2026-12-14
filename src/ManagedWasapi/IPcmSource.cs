namespace ManagedWasapi;

/// <summary>Provides interleaved stereo floating-point PCM at the requested output sample rate.</summary>
/// <remarks>The playback engine calls <see cref="Read(Span{float}, int, CancellationToken)"/> and <see cref="Seek(long, CancellationToken)"/> on its producer thread
/// and disposes the source on that thread. Implementations should return promptly so the engine
/// can process seeks and release the source. Samples normally range from -1 to 1.</remarks>
public interface IPcmSource : IDisposable
{
    /// <summary>Reads up to the requested number of stereo frames, advancing the source position.</summary>
    /// <param name="destination">The destination for interleaved left and right samples.</param>
    /// <param name="frames">The maximum number of frames to read.</param>
    /// <returns>The number of frames written, or zero at end of input.</returns>
    int Read(Span<float> destination, int frames);

    /// <summary>Moves the source position to a zero-based PCM frame.</summary>
    /// <param name="frame">The absolute frame index at the sample rate requested by the engine.</param>
    /// <returns><see langword="true"/> on success. Return <see langword="false"/> and leave the position unchanged
    /// if the source cannot seek to the requested frame.</returns>
    bool Seek(long frame);

    /// <summary>Reads stereo frames with optional cooperative cancellation.</summary>
    /// <param name="destination">The destination for interleaved left and right samples.</param>
    /// <param name="frames">Maximum number of stereo frames to read.</param>
    /// <param name="cancellationToken">Canceled when the producer is retired.</param>
    /// <returns>The number of frames read, or zero at end of input.</returns>
    int Read(Span<float> destination, int frames, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Read(destination, frames);
    }

    /// <summary>Attempts to seek to an absolute frame with optional cooperative cancellation.</summary>
    /// <param name="frame">Absolute stereo frame index at the requested sample rate.</param>
    /// <param name="cancellationToken">Canceled when the producer is retired.</param>
    /// <returns>True if the source moved to the requested frame.</returns>
    bool Seek(long frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Seek(frame);
    }
}
