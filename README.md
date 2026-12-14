# ManagedWasapi

[![NuGet](https://img.shields.io/nuget/v/ManagedWasapi)](https://www.nuget.org/packages/ManagedWasapi)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

ManagedWasapi renders stereo float PCM through Windows Audio Session API (WASAPI). It targets .NET 10 and has no managed runtime package dependencies. The Windows playback path originated in Aibell.

[Install](#install) · [Render a tone](#render-a-tone) · [Play a PCM source](#play-a-pcm-source) · [Build and test](#build-and-test)

| API | Use |
| --- | --- |
| `WasapiOutput` | Supply interleaved stereo float samples from a callback on the render thread. |
| `WasapiPlaybackEngine` | Play caller-supplied PCM with buffering, transport, volume, mute, balance, ten-band EQ, spectrum, and pitch-preserving speed control. |
| `WasapiRuntime` | Probe the default multimedia render endpoint and get a diagnostic if it cannot open. |

See the [playback guide](docs/playback.md), [device guide](docs/devices.md), and [publishing guide](docs/publishing.md).

## Install

```shell
dotnet add package ManagedWasapi
```

For a local checkout, adjust the relative path to the library project.

```xml
<ItemGroup>
  <ProjectReference Include="../ManagedWasapi/src/ManagedWasapi/ManagedWasapi.csproj" />
</ItemGroup>
```

## Render a tone

The callback receives two samples per frame at 48 kHz by default. Keep it short and use the span only while the callback is running.

```csharp
using ManagedWasapi;

if (!WasapiRuntime.IsAvailable(out string? reason))
{
    Console.Error.WriteLine(reason);
    return;
}

const uint rate = 48000;
double phase = 0;
using var output = new WasapiOutput(buffer =>
{
    for (int i = 0; i < buffer.Length; i += 2)
    {
        float sample = 0.02f * (float)Math.Sin(phase);
        buffer[i] = buffer[i + 1] = sample;
        phase += 2 * Math.PI * 440 / rate;
        if (phase >= 2 * Math.PI) phase -= 2 * Math.PI;
    }
}, rate);

output.Start();
await Task.Delay(500);
if (output.Failure is { } failure) throw failure;
output.Drain();
```

## Play a PCM source

The engine owns each source returned by the factory. This example generates a quiet half-second tone at the requested rate.

```csharp
using ManagedWasapi;

if (!WasapiRuntime.IsAvailable(out string? reason))
{
    Console.Error.WriteLine(reason);
    return;
}

using var engine = new WasapiPlaybackEngine();
var finished = new TaskCompletionSource<PlaybackSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
engine.StateChanged += (_, state) =>
{
    if (state.Status is PlaybackStatus.Ended or PlaybackStatus.Faulted)
        finished.TrySetResult(state);
};

await engine.LoadAsync(new PlaybackTrack((rate, token) =>
{
    token.ThrowIfCancellationRequested();
    return ValueTask.FromResult<IPcmSource>(new Tone(rate));
}, TimeSpan.FromSeconds(0.5)));
await engine.PlayAsync();
PlaybackSnapshot result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
if (result.Status == PlaybackStatus.Faulted)
    throw new InvalidOperationException(result.ErrorDetails);

sealed class Tone(uint rate) : IPcmSource
{
    private long position;

    public int Read(Span<float> destination, int frames)
    {
        int count = (int)Math.Min(frames, rate / 2 - position);
        for (int i = 0; i < count; i++)
        {
            float sample = 0.02f * (float)Math.Sin(2 * Math.PI * 440 * position++ / rate);
            destination[2 * i] = destination[2 * i + 1] = sample;
        }
        return count;
    }

    public bool Seek(long frame)
    {
        position = Math.Clamp(frame, 0, rate / 2);
        return true;
    }

    public void Dispose() { }
}
```

## Build and test

Run from the repository root with the .NET 10 SDK.

```powershell
dotnet restore ManagedWasapi.slnx --locked-mode
./make.ps1 build
./make.ps1 test --filter 'TestCategory!=Hardware'
./make.ps1 test
./make.ps1 format --verify-no-changes
./make.ps1 test --collect 'XPlat Code Coverage' --results-directory TestResults/coverage
$env:CONFIGURATION = 'Release'
./make.ps1 pack
```

Bash users can run the same actions through `./make.sh`. Coverage is reported in Cobertura XML under `TestResults/coverage`. The local package is written under `src/ManagedWasapi/bin/Release`. Hardware tests run automatically when Windows has a usable endpoint.

Licensed under the [MIT License](LICENSE).
