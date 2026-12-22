using Hako.Core;
using Hako.Core.Instances;

namespace Hako;

internal static class InstancePlayLogic
{
    public static PlayAvailability Evaluate(LauncherServices services, GameInstance instance) =>
        PlayAvailability.Evaluate(services.Store, services.Games, services.App, instance);

    public static string? Reason(this PlayAvailability availability) =>
        availability.ReasonKey is { } key ? HakoStrings.Get(key) : null;

    /// <summary>Starts the launch off the UI thread; the result is shown from GameLaunchCoordinator.RunStateChanged.</summary>
    public static void Launch(LauncherServices services, Guid instanceId) => _ = Task.Run(async () =>
    {
        try
        {
            await services.Games.LaunchAsync(instanceId);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Launch failed: {exception.GetType().Name}");
        }
    });

    public static void RetrySession(LauncherServices services) => _ = Task.Run(async () =>
    {
        try
        {
            await services.App.MinecraftSessions.ConnectForLaunchAsync();
        }
        catch (Exception)
        {
            // MinecraftSessions.Status and Error describe the failure.
        }
    });

    public static void OpenLog(string? path)
    {
        if (path is null || !File.Exists(path))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception)
        {
        }
    }
}
