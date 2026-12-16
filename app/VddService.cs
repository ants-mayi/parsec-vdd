using System;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;

namespace ParsecDisplay
{
    /// <summary>
    /// Native Windows Service running in Session 0.
    /// Keeps Parsec virtual display(s) alive from system boot across lock screen,
    /// user logoff, remote disconnect, and sleep / hibernate / Modern Standby.
    /// </summary>
    internal sealed class VddService : ServiceBase
    {
        EventWaitHandle _runningSignal;
        CancellationTokenSource _cts;
        Thread _watchdogThread;

        // Coalesce duplicate suspend/resume callbacks arriving from both
        // ServiceBase.OnPowerEvent and PowerEvents (powrprof.dll).
        int _suspendHandled;
        int _resumeHandled = 1;
        int _suspendedDisplayCount;
        int _lastPersistedCount;
        volatile bool _initialRestoreDone;
        readonly object _lifecycleLock = new object();

        public VddService()
        {
            ServiceName = ServiceRuntime.ServiceName;
            CanStop = true;
            CanShutdown = true;
            CanHandlePowerEvent = true;
            CanHandleSessionChangeEvent = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            Log.Info("VddService: starting");
            ServiceRuntime.IsRunningAsService = true;

            _runningSignal = ServiceRuntime.CreateRunningSignal();
            _cts = new CancellationTokenSource();

            Vdd.Controller.Start();

            try
            {
                PowerEvents.PowerModeChanged += OnPowerBroadcast;
            }
            catch (Exception ex)
            {
                Log.Warn("VddService: PowerEvents registration warning: {0}", ex.Message);
            }

            // Initialize displays and keep watchdog running off the SCM start thread
            // so SCM receives SERVICE_RUNNING promptly.
            Task.Run(() => EnsureInitialDisplays(_cts.Token));

            _watchdogThread = new Thread(() => WatchdogLoop(_cts.Token))
            {
                IsBackground = true,
                Name = "VddServiceWatchdog"
            };
            _watchdogThread.Start();

            Log.Info("VddService: started");
        }

        protected override void OnStop()
        {
            ShutdownService("OnStop");
        }

        protected override void OnShutdown()
        {
            ShutdownService("OnShutdown");
        }

        void ShutdownService(string reason)
        {
            Log.Info("VddService: stopping ({0})", reason);

            try { PowerEvents.PowerModeChanged -= OnPowerBroadcast; }
            catch { }

            _cts?.Cancel();
            try { _watchdogThread?.Join(3000); }
            catch { }

            // Persist current virtual display count before unplugging on shutdown/stop
            // so the next boot brings back the exact same number of virtual displays.
            try
            {
                var displays = Vdd.Core.GetDisplays();
                if (displays.Count > 0)
                    PersistDisplayCountIfChanged(displays.Count);

                for (int i = displays.Count - 1; i >= 0; i--)
                {
                    try { Vdd.Controller.RemoveDisplay(displays[i].DisplayIndex); }
                    catch (Exception ex)
                    {
                        Log.Warn("VddService: stop remove index {0} failed: {1}",
                            displays[i].DisplayIndex, ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("VddService: enumerate displays on stop failed: {0}", ex.Message);
            }

            Vdd.Controller.Stop();

            _runningSignal?.Dispose();
            _runningSignal = null;
            _cts?.Dispose();
            _cts = null;

            Log.Info("VddService: stopped");
        }

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            Log.Info("VddService: OnPowerEvent({0})", powerStatus);
            switch (powerStatus)
            {
                case PowerBroadcastStatus.Suspend:
                    HandleSuspend("SCM.Suspend");
                    break;

                case PowerBroadcastStatus.ResumeAutomatic:
                case PowerBroadcastStatus.ResumeSuspend:
                case PowerBroadcastStatus.ResumeCritical:
                    HandleResume("SCM." + powerStatus);
                    break;
            }
            return true;
        }

        void OnPowerBroadcast(object sender, PowerEvents.PowerBroadcastType type)
        {
            Log.Info("VddService: PowerEvents({0})", type);
            switch (type)
            {
                case PowerEvents.PowerBroadcastType.PBT_APMSUSPEND:
                case PowerEvents.PowerBroadcastType.PBT_APMSTANDBY:
                    HandleSuspend("PowerEvents." + type);
                    break;

                case PowerEvents.PowerBroadcastType.PBT_APMRESUMEAUTOMATIC:
                case PowerEvents.PowerBroadcastType.PBT_APMRESUMESUSPEND:
                case PowerEvents.PowerBroadcastType.PBT_APMRESUMESTANDBY:
                case PowerEvents.PowerBroadcastType.PBT_APMRESUMECRITICAL:
                    HandleResume("PowerEvents." + type);
                    break;
            }
        }

        protected override void OnSessionChange(SessionChangeDescription changeDescription)
        {
            Log.Info("VddService: SessionChange({0}, sessionId={1})",
                changeDescription.Reason, changeDescription.SessionId);

            // Never unplug virtual displays on lock, logoff, or remote disconnect.
            // On logon/unlock, make sure the host isn't left headless.
            if (changeDescription.Reason == SessionChangeReason.SessionLogon
                || changeDescription.Reason == SessionChangeReason.SessionUnlock)
            {
                var token = _cts?.Token ?? CancellationToken.None;
                Task.Run(() => EnsureMinimumDisplayIfHeadless(token));
            }
        }

        void HandleSuspend(string source)
        {
            if (Interlocked.Exchange(ref _suspendHandled, 1) != 0)
            {
                Log.Debug("VddService: duplicate suspend from {0} coalesced", source);
                return;
            }
            Interlocked.Exchange(ref _resumeHandled, 0);

            lock (_lifecycleLock)
            {
                try
                {
                    var snap = Vdd.Controller.Suspend();
                    _suspendedDisplayCount = snap.Count;
                    if (snap.Count > 0)
                        PersistDisplayCountIfChanged(snap.Count);
                    Log.Info("VddService: suspended via {0}, saved count={1}", source, _suspendedDisplayCount);
                }
                catch (Exception ex)
                {
                    Log.Warn("VddService: suspend failed ({0}): {1}", source, ex.Message);
                }
            }
        }

        void HandleResume(string source)
        {
            if (Interlocked.Exchange(ref _resumeHandled, 1) != 0)
            {
                Log.Debug("VddService: duplicate resume from {0} coalesced", source);
                return;
            }
            Interlocked.Exchange(ref _suspendHandled, 0);

            var token = _cts?.Token ?? CancellationToken.None;
            Task.Run(() =>
            {
                lock (_lifecycleLock)
                {
                    try
                    {
                        Log.Info("VddService: resuming via {0}", source);
                        Vdd.Controller.Resume();
                        if (!Vdd.Controller.WaitForReady(15000))
                        {
                            Log.Warn("VddService: resume timed out waiting for driver handle");
                            return;
                        }

                        int target = Math.Max(_suspendedDisplayCount, GetConfiguredDisplayCount());
                        EnsureDisplayCount(target, token);
                        Log.Info("VddService: resume complete (target={0})", target);
                    }
                    catch (Exception ex)
                    {
                        Log.Error("VddService: resume threw: {0}", ex);
                    }
                }
            }, token);
        }

        void EnsureInitialDisplays(CancellationToken token)
        {
            if (!Vdd.Controller.WaitForReady(15000))
            {
                Log.Warn("VddService: driver handle not ready within 15s at boot; watchdog will retry");
                return;
            }

            lock (_lifecycleLock)
            {
                int target = GetConfiguredDisplayCount();
                _lastPersistedCount = target;
                EnsureDisplayCount(target, token);
                _initialRestoreDone = true;
            }
        }

        void WatchdogLoop(CancellationToken token)
        {
            bool wasReady = false;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    bool ready = !Vdd.Controller.IsSuspended && Vdd.Controller.IsHandleReady;
                    if (ready && !wasReady)
                    {
                        // Driver just recovered or restarted: ensure configured virtual display(s) exist.
                        lock (_lifecycleLock)
                        {
                            if (!Vdd.Controller.IsSuspended)
                            {
                                int target = GetConfiguredDisplayCount();
                                _lastPersistedCount = target;
                                EnsureDisplayCount(target, token);
                                _initialRestoreDone = true;
                            }
                        }
                    }
                    else if (ready && _initialRestoreDone)
                    {
                        var parsecs = Vdd.Core.GetDisplays();
                        if (parsecs.Count > 0)
                        {
                            // Automatically persist user-adjusted virtual display count (e.g. 2 screens)
                            // so reboot restores the exact same count even before login.
                            PersistDisplayCountIfChanged(parsecs.Count);
                        }
                        else
                        {
                            EnsureMinimumDisplayIfHeadless(token);
                        }
                    }

                    wasReady = ready;
                }
                catch (Exception ex)
                {
                    Log.Warn("VddService: watchdog tick error: {0}", ex.Message);
                }

                if (token.WaitHandle.WaitOne(3000))
                    break;
            }
        }

        void PersistDisplayCountIfChanged(int count)
        {
            int clamped = Math.Max(1, Math.Min(count, Vdd.Core.MAX_DISPLAYS));
            if (clamped != _lastPersistedCount)
            {
                _lastPersistedCount = clamped;
                Config.ServiceDisplayCount = clamped;
                Log.Info("VddService: persisted ServiceDisplayCount={0}", clamped);
            }
        }

        void EnsureMinimumDisplayIfHeadless(CancellationToken token)
        {
            if (token.IsCancellationRequested || Vdd.Controller.IsSuspended || !Vdd.Controller.IsHandleReady)
                return;

            // Only auto-add during steady state when NO monitor at all (physical or virtual) is present,
            // so we never fight a user who explicitly removed extra displays or enabled AutoRemove mode.
            var parsecs = Vdd.Core.GetDisplays();
            if (parsecs.Count > 0)
                return;

            int physical = Vdd.Core.CountPhysicalMonitorsPnP();
            if (physical == 0)
            {
                lock (_lifecycleLock)
                {
                    if (Vdd.Controller.IsSuspended || token.IsCancellationRequested)
                        return;
                    if (Vdd.Core.GetDisplays().Count == 0 && Vdd.Core.CountPhysicalMonitorsPnP() == 0)
                    {
                        Log.Info("VddService: host has zero physical and virtual monitors, adding fallback virtual display");
                        EnsureDisplayCount(1, token);
                    }
                }
            }
        }

        void EnsureDisplayCount(int targetCount, CancellationToken token)
        {
            int clamped = Math.Max(0, Math.Min(targetCount, Vdd.Core.MAX_DISPLAYS));
            if (clamped == 0)
                return;

            int existing = Vdd.Core.GetDisplays().Count;
            int toAdd = Math.Max(0, clamped - existing);
            if (toAdd == 0)
                return;

            Log.Info("VddService: ensuring displays (existing={0}, target={1}, toAdd={2})",
                existing, clamped, toAdd);

            for (int i = 0; i < toAdd && !token.IsCancellationRequested; i++)
            {
                try
                {
                    Vdd.Controller.AddDisplay(out int idx);
                    Log.Info("VddService: added virtual display index={0}", idx);
                    if (i + 1 < toAdd)
                        Thread.Sleep(500);
                }
                catch (Exception ex)
                {
                    Log.Warn("VddService: AddDisplay {0}/{1} failed: {2}", i + 1, toAdd, ex.Message);
                    break;
                }
            }
        }

        static int GetConfiguredDisplayCount()
        {
            int count = Config.ServiceDisplayCount;
            if (count < 1) return 1;
            if (count > Vdd.Core.MAX_DISPLAYS) return Vdd.Core.MAX_DISPLAYS;
            return count;
        }
    }
}
