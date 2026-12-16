using System;
using System.Collections.Generic;

namespace ParsecDisplay
{
    public enum PhysicalDisplayMode
    {
        /// <summary>
        /// Keep virtual display(s) connected while automatically promoting an
        /// active physical display to Primary whenever a virtual display holds primary.
        /// </summary>
        KeepVirtualPreferPhysicalPrimary = 0,

        /// <summary>
        /// Automatically remove the auto-added fallback virtual display when a
        /// physical display is present, and re-add it when headless.
        /// </summary>
        RemoveVirtualWhenPhysicalPresent = 1
    }

    public enum PolicyAction
    {
        None = 0,
        SetPhysicalPrimary,
        AddFallbackVirtual,
        RemoveFallbackVirtual
    }

    public sealed class DisplaySnapshot
    {
        public string DeviceName { get; set; }
        public string DisplayName { get; set; }
        public int DisplayIndex { get; set; }
        public bool Active { get; set; }
        public bool Primary { get; set; }
        public bool IsVirtual { get; set; }
    }

    public sealed class PolicyDecision
    {
        public PolicyAction Action { get; set; }
        public string TargetDeviceName { get; set; }
        public int TargetDriverIndex { get; set; } = -1;
        public string Reason { get; set; }

        public static PolicyDecision None(string reason = null)
        {
            return new PolicyDecision { Action = PolicyAction.None, Reason = reason };
        }
    }

    /// <summary>
    /// Pure, side-effect-free decision engine for physical-vs-virtual display
    /// arbitration so both runtime code and offline unit tests exercise the exact
    /// same state transitions.
    /// </summary>
    public static class PhysicalDisplayPolicy
    {
        public static PolicyDecision Evaluate(
            PhysicalDisplayMode mode,
            bool preferPhysicalPrimary,
            bool fallbackAutoRemove,
            bool isSuspended,
            IReadOnlyList<DisplaySnapshot> allDisplays,
            int trackedFallbackIndex)
        {
            if (isSuspended || allDisplays == null)
                return PolicyDecision.None("suspended or no display snapshot");

            if (!preferPhysicalPrimary && !fallbackAutoRemove)
                return PolicyDecision.None("both physical-primary and fallback-auto-remove disabled");

            var activePhysical = new List<DisplaySnapshot>();
            var virtualDisplays = new List<DisplaySnapshot>();

            for (int i = 0; i < allDisplays.Count; i++)
            {
                var d = allDisplays[i];
                if (d == null) continue;

                if (d.IsVirtual)
                {
                    virtualDisplays.Add(d);
                }
                else if (d.Active && !string.IsNullOrWhiteSpace(d.DeviceName))
                {
                    activePhysical.Add(d);
                }
            }

            // Headless host: no active physical display and no virtual display at all.
            if (activePhysical.Count == 0 && virtualDisplays.Count == 0)
            {
                if (fallbackAutoRemove || preferPhysicalPrimary)
                {
                    return new PolicyDecision
                    {
                        Action = PolicyAction.AddFallbackVirtual,
                        Reason = "no active physical or virtual display present"
                    };
                }
                return PolicyDecision.None("no displays and auto-add disabled");
            }

            // Mode 1: Auto-remove tracked fallback virtual display when physical monitor returns.
            if (mode == PhysicalDisplayMode.RemoveVirtualWhenPhysicalPresent
                && fallbackAutoRemove
                && activePhysical.Count > 0
                && trackedFallbackIndex >= 0)
            {
                for (int i = 0; i < virtualDisplays.Count; i++)
                {
                    if (virtualDisplays[i].DisplayIndex == trackedFallbackIndex)
                    {
                        return new PolicyDecision
                        {
                            Action = PolicyAction.RemoveFallbackVirtual,
                            TargetDriverIndex = trackedFallbackIndex,
                            Reason = "physical display present in auto-remove mode"
                        };
                    }
                }
            }

            // Ensure a physical display is Primary whenever physical display(s) are active
            // and PreferPhysicalPrimary is enabled.
            if (preferPhysicalPrimary && activePhysical.Count > 0)
            {
                bool anyPhysicalIsPrimary = false;
                for (int i = 0; i < activePhysical.Count; i++)
                {
                    if (activePhysical[i].Primary)
                    {
                        anyPhysicalIsPrimary = true;
                        break;
                    }
                }

                if (!anyPhysicalIsPrimary)
                {
                    return new PolicyDecision
                    {
                        Action = PolicyAction.SetPhysicalPrimary,
                        TargetDeviceName = activePhysical[0].DeviceName,
                        Reason = "physical display connected while virtual display is primary"
                    };
                }
            }

            return PolicyDecision.None("display layout already satisfies policy");
        }
    }
}
