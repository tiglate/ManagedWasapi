using NUnit.Framework;

namespace ManagedWasapi.Tests;

[TestFixture]
[Category("Hardware")]
[NonParallelizable]
internal sealed class WasapiPlaybackTests
{
    private static WasapiOutput Open(AudioRenderCallback render)
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("WASAPI requires Windows.");
        try { return new WasapiOutput(render); }
        catch (InvalidOperationException error) when (error.InnerException is WasapiException native && native.Retryable)
        {
            Assert.Ignore($"No usable Windows render endpoint: {error.Message}");
            throw;
        }
    }

    [Test]
    public void RealEndpointRendersWholeFramesAndRestarts()
    {
        int count = 0;
        int unaligned = 0;
        using AutoResetEvent progress = new(false);
        using WasapiOutput output = Open(samples =>
        {
            if (samples.Length % 2 != 0) Interlocked.Increment(ref unaligned);
            Interlocked.Increment(ref count);
            progress.Set();
        });
        output.Start();
        Assert.That(progress.WaitOne(ScriptedStream.Limit), Is.True);
        output.Stop();
        int stopped = Volatile.Read(ref count);
        progress.Reset();
        Assert.That(progress.WaitOne(100), Is.False);
        output.Start();
        Assert.That(progress.WaitOne(ScriptedStream.Limit), Is.True);
        output.Stop();
        Assert.Multiple(() =>
        {
            Assert.That(count, Is.GreaterThan(stopped));
            Assert.That(unaligned, Is.Zero);
            Assert.That(output.Failure, Is.Null);
        });
    }

    [Test]
    public async Task EnginePlaysGeneratedSilenceToEof()
    {
        using (Open(_ => { })) { }
        Assert.That(WasapiRuntime.IsAvailable(out string? problem), Is.True, problem);
        using var engine = new WasapiPlaybackEngine();
        TaskCompletionSource<PlaybackSnapshot> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += (_, state) =>
        {
            if (state.Status is PlaybackStatus.Ended or PlaybackStatus.Faulted) done.TrySetResult(state);
        };
        var duration = TimeSpan.FromSeconds(.25);
        await engine.LoadAsync(new PlaybackTrack((rate, _) =>
            ValueTask.FromResult<IPcmSource>(new TestPcmSource(rate / 4, 0)), duration));
        await engine.PlayAsync();
        PlaybackSnapshot result = await done.Task.WaitAsync(ScriptedStream.Limit);
        Assert.That(result.Status, Is.EqualTo(PlaybackStatus.Ended), result.ErrorDetails);
        Assert.That(result.Position, Is.EqualTo(duration));
    }
}

[TestFixture]
internal sealed class WasapiRuntimeTests
{
    [Test]
    public void OffWindowsReturnsDiagnosticAndRejectsPlayback()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("This case exercises non-Windows runtime guards.");
        Assert.That(WasapiRuntime.IsAvailable(out string? problem), Is.False);
        Assert.That(problem, Does.Contain("Windows"));
        Assert.That(() => _ = new WasapiOutput(_ => { }), Throws.TypeOf<PlatformNotSupportedException>());
        Assert.That(() => _ = new WasapiPlaybackEngine(), Throws.TypeOf<PlatformNotSupportedException>());
    }
}
