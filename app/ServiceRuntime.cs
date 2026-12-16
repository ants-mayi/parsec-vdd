using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;

namespace ParsecDisplay
{
    /// <summary>
    /// Shared service identity and cross-session presence coordination between
    /// the Session 0 Windows Service and interactive user sessions (Tray / CLI).
    /// </summary>
    internal static class ServiceRuntime
    {
        public const string ServiceName = "ParsecVddService";
        public const string ServiceDisplayName = "Parsec Virtual Display Service";
        public const string ServiceDescription =
            "Keeps Parsec virtual display(s) connected from system boot across lock screen, logoff, and power transitions.";

        public const string GlobalRunningEventName = @"Global\ParsecDisplayVddServiceRunning";

        public static bool IsRunningAsService { get; set; }

        /// <summary>
        /// Create the global named event signaling that the Windows Service is
        /// actively running. Grants Everyone synchronize/read access so non-admin
        /// tray and CLI instances in interactive sessions can detect it.
        /// </summary>
        public static EventWaitHandle CreateRunningSignal()
        {
            var security = new EventWaitHandleSecurity();
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            security.AddAccessRule(new EventWaitHandleAccessRule(
                everyone,
                EventWaitHandleRights.Synchronize | EventWaitHandleRights.ReadPermissions,
                AccessControlType.Allow));

            return new EventWaitHandle(
                initialState: true,
                mode: EventResetMode.ManualReset,
                name: GlobalRunningEventName,
                createdNew: out _,
                eventSecurity: security);
        }

        /// <summary>
        /// Returns true if the ParsecVddService is currently running.
        /// Fast path checks the global named event; falls back to SCM query.
        /// </summary>
        public static bool IsServiceRunning()
        {
            if (IsRunningAsService)
                return true;

            try
            {
                if (EventWaitHandle.TryOpenExisting(
                    GlobalRunningEventName,
                    EventWaitHandleRights.Synchronize,
                    out var handle))
                {
                    handle.Dispose();
                    return true;
                }
            }
            catch
            {
                // Fall back to ServiceController below.
            }

            try
            {
                using (var sc = new ServiceController(ServiceName))
                {
                    return sc.Status == ServiceControllerStatus.Running
                        || sc.Status == ServiceControllerStatus.StartPending;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Returns true if ParsecVddService is registered in Windows SCM.
        /// </summary>
        public static bool IsServiceInstalled()
        {
            try
            {
                using (var sc = new ServiceController(ServiceName))
                {
                    _ = sc.Status;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Query the current SCM status of ParsecVddService, or null if not installed.
        /// </summary>
        public static ServiceControllerStatus? QueryServiceStatus()
        {
            try
            {
                using (var sc = new ServiceController(ServiceName))
                {
                    return sc.Status;
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
