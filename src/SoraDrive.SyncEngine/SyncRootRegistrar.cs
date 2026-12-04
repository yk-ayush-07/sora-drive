using System.Runtime.InteropServices;
using Windows.Storage.Provider;
using Windows.Win32;
using Windows.Win32.Storage.CloudFilters;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Registers a local directory as a Windows Cloud Files Sync Root via cfapi (cldflt.sys)
/// cleanly and idempotently across restarts and re-connections.
/// Explorer Navigation Pane integration is managed once for all clouds by ExplorerIntegrationManager.
/// </summary>
public sealed class SyncRootRegistrar
{
    public static readonly Guid SoraProviderGuid = new("8F2C1B4E-7D3A-4E91-9A2F-5E6C1D4B8A10");

    public Task RegisterAsync(string syncRootPath, string accountId, string displayName)
    {
        Directory.CreateDirectory(syncRootPath);

        // Remove any legacy WinRT StorageProvider registration so Windows does not create a duplicate
        // "SoraDrive" sidebar entry alongside ExplorerIntegrationManager's unified "Sora Drive" entry.
        UnregisterWinRtEntryIfPresent(accountId);

        if (!IsRegisteredToSoraDrive(syncRootPath))
        {
            RegisterNativeSyncRootWithRetry(syncRootPath, accountId);
        }

        return Task.CompletedTask;
    }

    private static void UnregisterWinRtEntryIfPresent(string accountId)
    {
        try
        {
            string targetId = $"SoraDrive!{accountId}";
            if (StorageProviderSyncRootManager.GetCurrentSyncRoots()
                .Any(root => string.Equals(root.Id, targetId, StringComparison.OrdinalIgnoreCase)))
            {
                StorageProviderSyncRootManager.Unregister(targetId);
            }
        }
        catch
        {
            // Optional when running unpackaged; ignore if WinRT SyncRootManager is unavailable.
        }
    }

    private static unsafe bool IsRegisteredToSoraDrive(string syncRootPath)
    {
        try
        {
            byte[] buffer = new byte[4096];
            fixed (byte* pBuf = buffer)
            {
                var hr = PInvoke.CfGetSyncRootInfoByPath(
                    syncRootPath,
                    CF_SYNC_ROOT_INFO_CLASS.CF_SYNC_ROOT_INFO_STANDARD,
                    pBuf,
                    (uint)buffer.Length,
                    out uint returned);

                if (hr.Failed || returned < (uint)Marshal.SizeOf<CF_SYNC_ROOT_STANDARD_INFO>())
                    return false;

                var info = (CF_SYNC_ROOT_STANDARD_INFO*)pBuf;
                return info->HydrationPolicy.Primary == CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL
                    && info->HydrationPolicy.Modifier.HasFlag(CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED);
            }
        }
        catch
        {
            return false;
        }
    }

    private unsafe void RegisterNativeSyncRootWithRetry(string syncRootPath, string accountId)
    {
        fixed (char* pProviderName = "SoraDrive")
        fixed (char* pProviderVer = "1.0.0")
        {
            var reg = new CF_SYNC_REGISTRATION
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
                ProviderName = pProviderName,
                ProviderVersion = pProviderVer,
                ProviderId = SoraProviderGuid
            };

            var policies = new CF_SYNC_POLICIES
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
                Hydration = new CF_HYDRATION_POLICY
                {
                    Primary = CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL,
                    Modifier = CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED
                },
                Population = new CF_POPULATION_POLICY
                {
                    Primary = CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_PARTIAL,
                    Modifier = CF_POPULATION_POLICY_MODIFIER.CF_POPULATION_POLICY_MODIFIER_NONE
                }
            };

            var hr = PInvoke.CfRegisterSyncRoot(
                syncRootPath,
                in reg,
                in policies,
                CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT);

            if (hr.Failed)
            {
                // If already registered (including via WinRT StorageProviderSyncRootManager), try updating in place first.
                hr = PInvoke.CfRegisterSyncRoot(
                    syncRootPath,
                    in reg,
                    in policies,
                    CF_REGISTER_FLAGS.CF_REGISTER_FLAG_UPDATE | CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT);
            }

            if (hr.Failed)
            {
                // Clean any stale or corrupt sync root metadata (WinRT + native) and re-register once.
                Unregister(syncRootPath, accountId);
                hr = PInvoke.CfRegisterSyncRoot(
                    syncRootPath,
                    in reg,
                    in policies,
                    CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT);
                hr.ThrowOnFailure();
            }
        }
    }

    public void Unregister(string syncRootPath, string accountId)
    {
        UnregisterWinRtEntryIfPresent(accountId);

        if (Directory.Exists(syncRootPath))
        {
            PInvoke.CfUnregisterSyncRoot(syncRootPath);
        }
    }
}
