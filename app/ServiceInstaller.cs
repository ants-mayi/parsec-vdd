using System;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace ParsecDisplay
{
    /// <summary>
    /// Installs, starts, stops, and uninstalls ParsecVddService directly via
    /// the Win32 Service Control Manager API (advapi32.dll), without external
    /// wrappers like WinSW or InstallUtil.
    /// </summary>
    internal static class ServiceInstaller
    {
        public static bool InstallAndStart(out string error)
        {
            error = null;
            var exePath = Assembly.GetExecutingAssembly().Location;
            if (string.IsNullOrEmpty(exePath))
            {
                error = "Could not resolve ParsecDisplay.exe path.";
                return false;
            }

            string binaryPath = $"\"{exePath}\" -service";
            IntPtr scm = Native.OpenSCManager(null, null, Native.SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero)
            {
                error = $"OpenSCManager failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
                return false;
            }

            IntPtr svc = IntPtr.Zero;
            try
            {
                svc = Native.OpenService(scm, ServiceRuntime.ServiceName, Native.SERVICE_ALL_ACCESS);
                if (svc == IntPtr.Zero)
                {
                    svc = Native.CreateService(
                        scm,
                        ServiceRuntime.ServiceName,
                        ServiceRuntime.ServiceDisplayName,
                        Native.SERVICE_ALL_ACCESS,
                        Native.SERVICE_WIN32_OWN_PROCESS,
                        Native.SERVICE_AUTO_START,
                        Native.SERVICE_ERROR_NORMAL,
                        binaryPath,
                        null,
                        IntPtr.Zero,
                        null,
                        null,
                        null);

                    if (svc == IntPtr.Zero)
                    {
                        error = $"CreateService failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
                        return false;
                    }
                }
                else
                {
                    // Update binary path & start type in case executable moved.
                    Native.ChangeServiceConfig(
                        svc,
                        Native.SERVICE_NO_CHANGE,
                        Native.SERVICE_AUTO_START,
                        Native.SERVICE_NO_CHANGE,
                        binaryPath,
                        null,
                        IntPtr.Zero,
                        null,
                        null,
                        null,
                        ServiceRuntime.ServiceDisplayName);
                }

                ConfigureServiceMetadata(svc);

                if (!Native.StartService(svc, 0, null))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != Native.ERROR_SERVICE_ALREADY_RUNNING)
                    {
                        error = $"StartService failed: {new Win32Exception(err).Message}";
                        return false;
                    }
                }

                using (var sc = new ServiceController(ServiceRuntime.ServiceName))
                {
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                }

                Log.Info("Service '{0}' installed and started ({1})", ServiceRuntime.ServiceName, binaryPath);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Error("InstallAndStart failed: {0}", ex);
                return false;
            }
            finally
            {
                if (svc != IntPtr.Zero) Native.CloseServiceHandle(svc);
                Native.CloseServiceHandle(scm);
            }
        }

        public static bool StopAndUninstall(out string error)
        {
            error = null;
            IntPtr scm = Native.OpenSCManager(null, null, Native.SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero)
            {
                error = $"OpenSCManager failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
                return false;
            }

            IntPtr svc = IntPtr.Zero;
            try
            {
                svc = Native.OpenService(scm, ServiceRuntime.ServiceName, Native.SERVICE_ALL_ACCESS);
                if (svc == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == Native.ERROR_SERVICE_DOES_NOT_EXIST)
                        return true;

                    error = $"OpenService failed: {new Win32Exception(err).Message}";
                    return false;
                }

                try
                {
                    using (var sc = new ServiceController(ServiceRuntime.ServiceName))
                    {
                        if (sc.Status != ServiceControllerStatus.Stopped
                            && sc.Status != ServiceControllerStatus.StopPending)
                        {
                            sc.Stop();
                        }
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("StopService wait warning: {0}", ex.Message);
                }

                if (!Native.DeleteService(svc))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != Native.ERROR_SERVICE_MARKED_FOR_DELETE)
                    {
                        error = $"DeleteService failed: {new Win32Exception(err).Message}";
                        return false;
                    }
                }

                Log.Info("Service '{0}' stopped and uninstalled", ServiceRuntime.ServiceName);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Error("StopAndUninstall failed: {0}", ex);
                return false;
            }
            finally
            {
                if (svc != IntPtr.Zero) Native.CloseServiceHandle(svc);
                Native.CloseServiceHandle(scm);
            }
        }

        static void ConfigureServiceMetadata(IntPtr svc)
        {
            // Set service description
            var desc = new Native.SERVICE_DESCRIPTION
            {
                lpDescription = ServiceRuntime.ServiceDescription
            };
            IntPtr descPtr = Marshal.AllocHGlobal(Marshal.SizeOf(desc));
            try
            {
                Marshal.StructureToPtr(desc, descPtr, false);
                Native.ChangeServiceConfig2(svc, Native.SERVICE_CONFIG_DESCRIPTION, descPtr);
            }
            finally
            {
                Marshal.FreeHGlobal(descPtr);
            }

            // Configure automatic restart on failure (3s, 5s, 10s; reset after 1 day)
            var actions = new[]
            {
                new Native.SC_ACTION { Type = Native.SC_ACTION_RESTART, Delay = 3000 },
                new Native.SC_ACTION { Type = Native.SC_ACTION_RESTART, Delay = 5000 },
                new Native.SC_ACTION { Type = Native.SC_ACTION_RESTART, Delay = 10000 },
            };

            int actionSize = Marshal.SizeOf(typeof(Native.SC_ACTION));
            IntPtr actionsPtr = Marshal.AllocHGlobal(actionSize * actions.Length);
            IntPtr failurePtr = IntPtr.Zero;
            try
            {
                for (int i = 0; i < actions.Length; i++)
                    Marshal.StructureToPtr(actions[i], IntPtr.Add(actionsPtr, i * actionSize), false);

                var failure = new Native.SERVICE_FAILURE_ACTIONS
                {
                    dwResetPeriod = 86400,
                    lpRebootMsg = null,
                    lpCommand = null,
                    cActions = actions.Length,
                    lpsaActions = actionsPtr
                };

                failurePtr = Marshal.AllocHGlobal(Marshal.SizeOf(failure));
                Marshal.StructureToPtr(failure, failurePtr, false);
                Native.ChangeServiceConfig2(svc, Native.SERVICE_CONFIG_FAILURE_ACTIONS, failurePtr);
            }
            finally
            {
                if (failurePtr != IntPtr.Zero) Marshal.FreeHGlobal(failurePtr);
                Marshal.FreeHGlobal(actionsPtr);
            }
        }

        static class Native
        {
            public const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
            public const uint SERVICE_ALL_ACCESS = 0xF01FF;
            public const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
            public const uint SERVICE_AUTO_START = 0x00000002;
            public const uint SERVICE_ERROR_NORMAL = 0x00000001;
            public const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;

            public const int SERVICE_CONFIG_DESCRIPTION = 1;
            public const int SERVICE_CONFIG_FAILURE_ACTIONS = 2;
            public const int SC_ACTION_RESTART = 1;

            public const int ERROR_SERVICE_ALREADY_RUNNING = 1056;
            public const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;
            public const int ERROR_SERVICE_MARKED_FOR_DELETE = 1072;

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct SERVICE_DESCRIPTION
            {
                public string lpDescription;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct SC_ACTION
            {
                public int Type;
                public uint Delay;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct SERVICE_FAILURE_ACTIONS
            {
                public int dwResetPeriod;
                public string lpRebootMsg;
                public string lpCommand;
                public int cActions;
                public IntPtr lpsaActions;
            }

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr OpenSCManager(string lpMachineName, string lpDatabaseName, uint dwDesiredAccess);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr CreateService(
                IntPtr hSCManager,
                string lpServiceName,
                string lpDisplayName,
                uint dwDesiredAccess,
                uint dwServiceType,
                uint dwStartType,
                uint dwErrorControl,
                string lpBinaryPathName,
                string lpLoadOrderGroup,
                IntPtr lpdwTagId,
                string lpDependencies,
                string lpServiceStartName,
                string lpPassword);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool ChangeServiceConfig(
                IntPtr hService,
                uint dwServiceType,
                uint dwStartType,
                uint dwErrorControl,
                string lpBinaryPathName,
                string lpLoadOrderGroup,
                IntPtr lpdwTagId,
                string lpDependencies,
                string lpServiceStartName,
                string lpPassword,
                string lpDisplayName);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool ChangeServiceConfig2(IntPtr hService, int dwInfoLevel, IntPtr lpInfo);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool StartService(IntPtr hService, int dwNumServiceArgs, string[] lpServiceArgVectors);

            [DllImport("advapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool DeleteService(IntPtr hService);

            [DllImport("advapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CloseServiceHandle(IntPtr hSCObject);
        }
    }
}
