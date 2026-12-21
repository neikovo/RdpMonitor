using RdpMonitor.Shared;

namespace RdpMonitor.Agent;

/// <summary>Where the agent keeps its files (C:\ProgramData\RdpMonitor) and how it checks them before use.</summary>
public static class AgentData
{
    private static string? _dir;

    /// <summary>The data folder, created and locked to SYSTEM and Administrators on first use (audit finding 4).</summary>
    public static string Dir => _dir ??= FileProtection.PrepareDataFolder();

    public static string PathOf(string fileName) => Path.Combine(Dir, fileName);

    /// <summary>
    /// A file of ours that was created by another account (e.g. an ordinary user, in advance, to read the API key or
    /// plant fake events) is not used: it is renamed to *.untrusted-DATE (kept for investigation) and a fresh one is
    /// made. Returns false in that case.
    /// </summary>
    public static bool CheckOwner(string path, ILogger logger)
    {
        if (!File.Exists(path)) return true;
        if (FileProtection.HasTrustedOwner(path, out var owner)) return true;

        var aside = $"{path}.untrusted-{DateTime.Now:yyyyMMdd-HHmmss}";
        try
        {
            File.Move(path, aside);
            FileProtection.Restrict(aside);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "SECURITY: {File} belongs to {Owner} and could not be moved aside", path, owner);
            return false;
        }
        logger.LogError("SECURITY: {File} was created by {Owner}, not by SYSTEM or an administrator. It was NOT used and was renamed to {Aside}. " +
                        "Someone may have tried to read or plant agent data on this computer.", path, owner, aside);
        return false;
    }
}
