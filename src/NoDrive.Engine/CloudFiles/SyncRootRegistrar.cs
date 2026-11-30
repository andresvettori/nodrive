using System.Security.Principal;
using Microsoft.Win32;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.CloudFilters;
using NoDrive.Engine.Infrastructure;

namespace NoDrive.Engine.CloudFiles;

/// <summary>
/// Registers NoDrive's sync root and applies the Explorer-integration Flags value (ADR-0009).
/// Rules measured in P0: Register() writes Flags=34 (blank Status column, brown icons, no verbs); Flags=1058 gives the native OneDrive-like
/// experience; Users may write that key without elevation; and Register() on an EXISTING root resets Flags to 34, so a registered root
/// is never re-registered: it is only connected, and Flags are re-applied if they drifted.
/// </summary>
internal static class SyncRootRegistrar
{
    public const int ShellIntegrationFlags = 1058;
    public const string ProviderName = "NoDrive";
    public static string ProviderVersion => BuildInfo.Version;
    public static readonly Guid ProviderId = new("3b0c8d5e-6a47-4f43-9c1e-5d2f7a9b1c42");

    public static string SyncRootId => $"NoDrive!{WindowsIdentity.GetCurrent().User!.Value}!Personal";
    private static string KeyPath => @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\" + SyncRootId;

    public static bool IsRegistered()
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
        return key is not null;
    }

    private static string? ReadMarker()
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
        return key?.GetValue("NoDriveHydration") as string ?? "progressive";   // registrations before ADR-0010 have no marker
    }

    private static void WriteMarker(string value)
    {
        try { using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true); key?.SetValue("NoDriveHydration", value, RegistryValueKind.String); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { Log.Warn($"could not record the hydration policy: {ex.Message}"); }
    }

    /// <summary>The folder the current registration points at, or null when unavailable.</summary>
    public static string? RegisteredPath()
    {
        try { return StorageProviderSyncRootManager.GetSyncRootInformationForId(SyncRootId).Path.Path; }
        catch (Exception) { return null; }
    }

    public static int? ReadFlags()
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
        return key?.GetValue("Flags") as int?;
    }

    /// <summary>Registers (only when not yet registered) and makes sure Flags are 1058. Returns a short human-readable outcome.</summary>
    public static async Task<(bool Fresh, string Outcome)> EnsureRegisteredAsync(string rootPath, string configuredPolicy = "full")
    {
        Directory.CreateDirectory(rootPath);
        string outcome;
        if (IsRegistered() && RegisteredPath() is { } oldPath && !string.Equals(oldPath.TrimEnd('\\'), rootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            Log.Info($"sync root moves from {oldPath} to {rootPath}: replacing the registration");
            Unregister();                                                // placeholders never opened are removed by Windows; downloaded files stay
        }
        bool fresh = !IsRegistered();
        // Full (default, ADR-0010): the whole file is downloaded on first access, like OneDrive; Photos and other packaged apps cancel slow partial reads and call the file corrupted.
        // NODRIVE_HYDRATION=progressive switches back (re-registers once).
        string wanted = string.Equals(Environment.GetEnvironmentVariable("NODRIVE_HYDRATION") ?? configuredPolicy, "progressive", StringComparison.OrdinalIgnoreCase) ? "progressive" : "full";
        bool policyChanged = !fresh && !string.Equals(ReadMarker(), wanted, StringComparison.Ordinal);
        if (fresh || policyChanged)
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(rootPath);
            var info = new StorageProviderSyncRootInfo
            {
                Id = SyncRootId,
                Path = folder,
                DisplayNameResource = ProviderName,
                IconResource = $"{Environment.ProcessPath},0",
                Version = ProviderVersion,
                ProviderId = ProviderId,
                HydrationPolicy = wanted == "full" ? StorageProviderHydrationPolicy.Full : StorageProviderHydrationPolicy.Progressive,
                HydrationPolicyModifier = StorageProviderHydrationPolicyModifier.AutoDehydrationAllowed,
                PopulationPolicy = StorageProviderPopulationPolicy.Full,                // on demand; the engine prefetches heavy folders itself (E3c)
                InSyncPolicy = StorageProviderInSyncPolicy.FileLastWriteTime | StorageProviderInSyncPolicy.DirectoryLastWriteTime,
                HardlinkPolicy = StorageProviderHardlinkPolicy.None,
                ShowSiblingsAsGroup = false,
                AllowPinning = true,
                Context = CryptographicBuffer.ConvertStringToBinary(SyncRootId, BinaryStringEncoding.Utf8),
            };
            StorageProviderSyncRootManager.Register(info);
            outcome = fresh ? $"registered ({wanted})" : $"re-registered with the {wanted} hydration policy";
            WriteMarker(wanted);
        }
        else { outcome = "already registered (not re-registered: that would reset the shell flags)"; }

        if (PackageIdentity.IsPackaged)
        {
            // Store build. EXPERIMENT (no outside-the-package task): write Flags and IconResource and delete AUMID directly, plus a probe value, then check the REAL key with reg query from a normal shell.
            // AUMID, which Windows adds when the registration is made from a packaged app, makes Explorer lose the Status column and the Keep/Free-up verbs (measured on Windows 11 ARM64).
            outcome += "; in-process: " + ApplyStorePackageValues();
            _ = Task.Run(async () => { await Task.Delay(15_000); Log.Info("late re-apply (15 s after connecting): " + ApplyStorePackageValues()); });
        }
        else if (ReadFlags() != ShellIntegrationFlags)
        {
            outcome += TryApplyFlags(out string why) ? $"; shell flags set to {ShellIntegrationFlags}" : $"; shell flags NOT applied ({why}): Explorer verbs and Status column will be limited";
        }
        return (fresh, outcome);
    }

    private static string ApplyStorePackageValues()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true);
            if (key is null) { return "sync root key not found"; }
            key.SetValue("Flags", ShellIntegrationFlags, RegistryValueKind.DWord);
            key.SetValue("IconResource", $"{Environment.ProcessPath},0", RegistryValueKind.ExpandString);
            key.DeleteValue("AUMID", throwOnMissingValue: false);
            key.SetValue("NoDriveProbe", DateTime.Now.ToString("s"), RegistryValueKind.String);
            key.SetValue("NoDriveProbeDword", 1058, RegistryValueKind.DWord);
            return $"written (flags {key.GetValue("Flags")}, aumid {(key.GetValue("AUMID") is null ? "gone" : "still there")} as seen by the package)";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return "failed: " + ex.Message; }
    }

    public static bool TryApplyFlags(out string reason)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true);
            if (key is null) { reason = "sync root key not found"; return false; }
            key.SetValue("Flags", ShellIntegrationFlags, RegistryValueKind.DWord);
            reason = "ok";
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>Removes the registration. WARNING (platform behaviour): unhydrated placeholders under the root are deleted from disk.</summary>
    public static void Unregister()
    {
        try { StorageProviderSyncRootManager.Unregister(SyncRootId); }
        catch (Exception ex) { Log.Warn($"Unregister: {ex.Message}"); }
    }

    /// <summary>Removes the registration and makes sure it is really gone: the API call first, then CfUnregisterSyncRoot, then deleting the key (from outside the package when packaged: see PackageRemoval). Returns a short log line.</summary>
    public static string UnregisterRobust()
    {
        Unregister();
        if (!IsRegistered()) { return "unregistered"; }
        string steps = "Unregister left the key";
        if (RegisteredPath() is { } path) { steps += $"; CfUnregisterSyncRoot 0x{PInvoke.CfUnregisterSyncRoot(path).Value:X}"; }
        if (IsRegistered())
        {
            if (PackageIdentity.IsPackaged)
            {
                try { string outside = PackageRemoval.RunOutsidePackage("NoDriveUnregister", $"reg.exe delete \"HKLM\\{KeyPath}\" /f"); steps += "; outside the package: " + outside; }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException) { steps += $"; outside delete failed: {ex.Message}"; }
            }
            else { steps += $"; key delete: {TryDeleteKey()}"; }
        }
        return $"{steps}; registered afterwards: {IsRegistered()}";
    }

    /// <summary>Last resort for a registration the API will not remove: deletes the sync root key. Returns "ok" or the reason.</summary>
    public static string TryDeleteKey()
    {
        try { Registry.LocalMachine.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false); return IsRegistered() ? "still there" : "ok"; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { return ex.Message; }
    }

    /// <summary>True when <paramref name="path"/> already lies inside some other provider's sync root (for example OneDrive's folder).</summary>
    public static unsafe bool IsInsideForeignSyncRoot(string path, out string providerName)
    {
        providerName = "";
        if (!Directory.Exists(path)) { return false; }
        const int size = 4096;
        byte* buf = stackalloc byte[size];
        uint returned;
        fixed (char* p = path)
        {
            if (PInvoke.CfGetSyncRootInfoByPath(new PCWSTR(p), CF_SYNC_ROOT_INFO_CLASS.CF_SYNC_ROOT_INFO_PROVIDER, buf, size, &returned).Failed) { return false; }
        }
        providerName = ((CF_SYNC_ROOT_PROVIDER_INFO*)buf)->ProviderName.ToString();
        return !providerName.Equals(ProviderName, StringComparison.OrdinalIgnoreCase);
    }
}
