namespace ManagedWasapi;

/// <summary>Checks whether Windows can open the default multimedia render endpoint.</summary>
public static class WasapiRuntime
{
    /// <summary>Attempts to open and close a shared-mode stereo float stream without playing audio.</summary>
    /// <param name="problem">A diagnostic message if the probe failed, or null on success.</param>
    /// <returns>True if a stream opened at the default 48 kHz callback rate.</returns>
    public static bool IsAvailable(out string? problem)
    {
        try
        {
            using WasapiOutput output = new(_ => { });
            problem = null;
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or PlatformNotSupportedException)
        {
            problem = error.Message;
            return false;
        }
    }
}
