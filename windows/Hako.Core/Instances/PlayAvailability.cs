namespace Hako.Core.Instances;

/// <summary>Why a build cannot be launched now, in the order of GameLaunchCoordinator.disabledReason on macOS.</summary>
public sealed record PlayAvailability(bool Enabled, string? ReasonKey, bool CanRetrySession = false)
{
    public static PlayAvailability Evaluate(InstanceStore store, GameLaunchCoordinator games, AppCoordinator app, GameInstance instance)
    {
        if (store.IsContentBusy(instance.Id))
        {
            return new(false, "PlayBlockedFilesBusy");
        }

        if (instance.State != InstanceInstallationState.Ready)
        {
            return new(false, "PlayBlockedNotReady");
        }

        var run = games.GetState(instance.Id);
        if (run?.Phase == GameRunPhase.Preparing)
        {
            return new(false, "PlayPreparing");
        }

        if (run?.Phase == GameRunPhase.Running || store.IsLaunchBusy(instance.Id))
        {
            return new(false, "PlayBlockedRunning");
        }

        if (instance.OfflineMode)
        {
            return OfflineUsername.IsValid(instance.OfflineUsername) ? new(true, null) : new(false, "PlayBlockedOfflineName");
        }

        // The Minecraft token itself is refreshed when the launch starts, so only a missing profile blocks here.
        var account = app.Account;
        if (account is null || string.IsNullOrWhiteSpace(account.MinecraftProfileId) || string.IsNullOrWhiteSpace(account.MicrosoftRefreshToken))
        {
            return new(false, "PlayBlockedNoSession");
        }

        var sessions = app.MinecraftSessions;
        if (sessions.Status == MinecraftSessionStatus.Failed && sessions.Error is { } error)
        {
            return new(false, error.ResourceKey(), CanRetrySession: true);
        }

        return new(true, null);
    }
}
