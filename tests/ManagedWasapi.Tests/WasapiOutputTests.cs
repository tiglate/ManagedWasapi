using System.Runtime.InteropServices;
using NUnit.Framework;

namespace ManagedWasapi.Tests;

[TestFixture]
internal sealed class WasapiOutputTests
{
    private static readonly TimeSpan Limit = ScriptedStream.Limit;

    [Test]
    public void StereoFloatHasTheWindowsAbi()
    {
        var format = NativeWasapiStream.StereoFloat(44100);
        Assert.Multiple(() =>
        {
            Assert.That(Marshal.SizeOf<NativeWasapiStream.WaveFormat>(), Is.EqualTo(40));
            Assert.That(Marshal.OffsetOf<NativeWasapiStream.WaveFormat>("ValidBits").ToInt32(), Is.EqualTo(18));
            Assert.That(Marshal.OffsetOf<NativeWasapiStream.WaveFormat>("SubFormat").ToInt32(), Is.EqualTo(24));
            Assert.That(format.Tag, Is.EqualTo(0xFFFE));
            Assert.That(format.Channels, Is.EqualTo(2));
            Assert.That(format.ExtraSize, Is.EqualTo(22));
            Assert.That(format.ChannelMask, Is.EqualTo(3));
            Assert.That(format.BlockAlign, Is.EqualTo(8));
            Assert.That(format.BytesPerSecond, Is.EqualTo(352800));
            Assert.That(format.SubFormat, Is.EqualTo(new Guid("00000003-0000-0010-8000-00AA00389B71")));
            Assert.That(NativeWasapiStream.StreamFlags, Is.EqualTo(0x88040000u));
        });
    }

    [Test]
    public void PairsBuffersAndClearsUnwrittenSamples()
    {
        ScriptedStream stream = null!;
        float[] packet = [];
        using var output = new WasapiOutput(buffer => buffer[0] = .25f, 48000, (_, ready) =>
            stream = new ScriptedStream(ready) { Released = (samples, _) => packet = samples }, Limit);

        output.Start();
        output.Start();
        output.Stop();
        int count = stream.Acquired;
        stream.Signal();
        output.Stop();
        Assert.Multiple(() =>
        {
            Assert.That(stream.Starts, Is.EqualTo(1));
            Assert.That(stream.Stops, Is.EqualTo(1));
            Assert.That(stream.Releases, Is.EqualTo(count));
            Assert.That(stream.Acquired, Is.EqualTo(count));
            Assert.That(packet[0], Is.EqualTo(.25f));
            Assert.That(packet.Skip(1), Is.All.Zero);
        });
        output.Start();
        output.Dispose();
        output.Dispose();
        Assert.That(stream.Starts, Is.EqualTo(2));
        Assert.That(stream.DisposedOn, Is.EqualTo(stream.Owner));
    }

    [Test]
    public void CallbackFailureIsTerminalAndReleasesSilence()
    {
        ScriptedStream stream = null!;
        int opens = 0;
        bool silent = false;
        var original = new InvalidDataException("render fault");
        using var output = new WasapiOutput(_ => throw original, 48000, (_, ready) =>
        {
            opens++;
            return stream = new ScriptedStream(ready) { Released = (_, flag) => silent = flag };
        }, Limit);
        Assert.That(output.Start, Throws.InvalidOperationException);
        Assert.Multiple(() =>
        {
            Assert.That(output.Failure?.InnerException, Is.SameAs(original));
            Assert.That(silent, Is.True);
            Assert.That(stream.Releases, Is.EqualTo(1));
            Assert.That(opens, Is.EqualTo(1));
        });
    }

    [Test]
    public void InvalidPaddingFailsBeforeAcquiring()
    {
        ScriptedStream stream = null!;
        using var output = new WasapiOutput(_ => { }, 48000, (_, ready) =>
            stream = new ScriptedStream(ready) { Queued = 65 }, Limit);
        Assert.That(output.Start, Throws.InvalidOperationException);
        Assert.That(output.Failure, Is.TypeOf<InvalidDataException>());
        Assert.That(stream.Acquired, Is.Zero);
    }

    [Test]
    public void StartupFailureIsReportedToTheConstructor()
    {
        var error = new WasapiException("open test endpoint", unchecked((int)0x80070490));
        var thrown = Assert.Throws<InvalidOperationException>(() =>
            _ = new WasapiOutput(_ => { }, 48000, (_, _) => throw error, Limit));
        Assert.That(thrown!.InnerException, Is.SameAs(error));
    }

    [Test]
    public async Task OpenTimeoutReturnsBeforeNativeOpenAndWorkerOwnsLateCleanup()
    {
        using ManualResetEventSlim unblock = new(false);
        TaskCompletionSource<ScriptedStream> acquired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.That(() => _ = new WasapiOutput(_ => { }, 48000, (_, ready) =>
            {
                unblock.Wait(Limit);
                var stream = new ScriptedStream(ready);
                acquired.TrySetResult(stream);
                return stream;
            }, TimeSpan.FromMilliseconds(100)), Throws.TypeOf<TimeoutException>());
            Assert.That(acquired.Task.IsCompleted, Is.False);
        }
        finally
        {
            unblock.Set();
        }
        ScriptedStream late = await acquired.Task.WaitAsync(Limit);
        await late.Closed.Task.WaitAsync(Limit);
        Assert.That(late.DisposedOn, Is.EqualTo(late.Owner));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CallbackCanStopOrDisposeItself(bool dispose)
    {
        WasapiOutput output = null!;
        ScriptedStream stream = null!;
        int calls = 0;
        output = new WasapiOutput(_ =>
        {
            Interlocked.Increment(ref calls);
            if (dispose) output.Dispose();
            else output.Stop();
        }, 48000, (_, ready) => stream = new ScriptedStream(ready), Limit);
        using (output)
        {
            if (dispose)
            {
                try { output.Start(); }
                catch (ObjectDisposedException) { /* The callback may close before Start acknowledges. */ }
                await stream.Closed.Task.WaitAsync(Limit);
            }
            else
            {
                output.Start();
                output.Stop();
            }
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(stream.Releases, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ExternalStopWaitsForTheInFlightCallback()
    {
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        int callbacks = 0;
        ScriptedStream stream = null!;
        using var output = new WasapiOutput(_ =>
        {
            Interlocked.Increment(ref callbacks);
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
        }, 48000, (_, ready) => stream = new ScriptedStream(ready), Limit);

        stream.Released = (_, _) => stream.Queued = stream.Capacity;
        Task start = Task.Factory.StartNew(output.Start, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? stop = null;
        try
        {
            Assert.That(entered.Wait(Limit), Is.True);
            TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stop = Task.Factory.StartNew(() =>
            {
                stopping.TrySetResult();
                output.Stop();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await stopping.Task.WaitAsync(Limit);
            Assert.That(stop.IsCompleted, Is.False);
        }
        finally { release.Set(); }
        await Task.WhenAll(start, stop!).WaitAsync(Limit);
        Assert.That(stream.Releases, Is.EqualTo(1));
        Assert.That(callbacks, Is.EqualTo(1));
    }

    [Test]
    public void TerminalNativeFormatFailureDoesNotReopen()
    {
        int opens = 0;
        using var output = new WasapiOutput(_ => { }, 48000, (_, ready) =>
        {
            opens++;
            return new ScriptedStream(ready)
            {
                Starting = () => throw new WasapiException("start test stream", unchecked((int)0x88890008))
            };
        }, Limit);
        Assert.That(output.Start, Throws.InvalidOperationException);
        Assert.That(output.Failure, Is.TypeOf<WasapiException>());
        Assert.That(opens, Is.EqualTo(1));
    }

    [Test]
    public async Task InvalidationReopensAtTheSameRateAndResumes()
    {
        ScriptedStream first = null!;
        TaskCompletionSource<ScriptedStream> reopened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0;
        uint reopenedRate = 0;
        using var output = new WasapiOutput(_ => { }, 44100, (rate, ready) =>
        {
            var stream = new ScriptedStream(ready);
            if (++opens == 1) first = stream;
            else if (opens == 2) throwAfterClosing(stream);
            else
            {
                reopenedRate = rate;
                reopened.TrySetResult(stream);
            }
            return stream;
        }, Limit);
        output.Start();
        first.LoseDevice = true;
        first.Signal();
        ScriptedStream replacement = await reopened.Task.WaitAsync(Limit);
        await replacement.Started.Task.WaitAsync(Limit);
        Assert.Multiple(() =>
        {
            Assert.That(first.Closed.Task.IsCompleted, Is.True);
            Assert.That(reopenedRate, Is.EqualTo(44100));
            Assert.That(output.Failure, Is.Null);
        });

        static void throwAfterClosing(ScriptedStream stream)
        {
            stream.Dispose();
            throw new WasapiException("find test endpoint", unchecked((int)0x80070490));
        }
    }

    [Test]
    public async Task DisposingDuringRecoveryClosesAnEndpointThatOpensLate()
    {
        ScriptedStream first = null!;
        ScriptedStream replacement = null!;
        using ManualResetEventSlim unblock = new(false);
        using ManualResetEventSlim opening = new(false);
        int attempts = 0;
        using var output = new WasapiOutput(_ => { }, 48000, (_, ready) =>
        {
            if (++attempts == 1) return first = new ScriptedStream(ready);
            replacement = new ScriptedStream(ready);
            opening.Set();
            unblock.Wait(Limit);
            return replacement;
        }, TimeSpan.FromMilliseconds(200));
        output.Start();
        first.LoseDevice = true;
        first.Signal();
        try
        {
            Assert.That(opening.Wait(Limit), Is.True);
            output.Dispose();
            Assert.That(replacement.Closed.Task.IsCompleted, Is.False);
        }
        finally { unblock.Set(); }
        await replacement.Closed.Task.WaitAsync(Limit);
        Assert.That(replacement.Starts, Is.Zero);
    }
}
