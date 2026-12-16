using System;
using System.Collections.Generic;
using ParsecDisplay;

namespace ParsecDisplay.Tests
{
    internal static class Program
    {
        static int _passed;
        static int _failed;

        static int Main()
        {
            Console.WriteLine("Running PhysicalDisplayPolicy boundary tests...");

            // 1. Normal cases (Happy Path)
            Test("Normal: KeepVirtual mode promotes physical display when virtual is primary", () =>
            {
                var displays = new List<DisplaySnapshot>
                {
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY1", DisplayName = "PSCCDD0", DisplayIndex = 0, Active = true, Primary = true, IsVirtual = true },
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY2", DisplayName = "DEL41A2", DisplayIndex = -1, Active = true, Primary = false, IsVirtual = false },
                };

                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.KeepVirtualPreferPhysicalPrimary,
                    preferPhysicalPrimary: true,
                    fallbackAutoRemove: false,
                    isSuspended: false,
                    allDisplays: displays,
                    trackedFallbackIndex: -1);

                AssertEqual(PolicyAction.SetPhysicalPrimary, d.Action, "Action");
                AssertEqual(@"\\.\DISPLAY2", d.TargetDeviceName, "TargetDeviceName");
            });

            Test("Normal: KeepVirtual mode does nothing when a physical display is already primary", () =>
            {
                var displays = new List<DisplaySnapshot>
                {
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY1", DisplayName = "PSCCDD0", DisplayIndex = 0, Active = true, Primary = false, IsVirtual = true },
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY2", DisplayName = "DEL41A2", DisplayIndex = -1, Active = true, Primary = false, IsVirtual = false },
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY3", DisplayName = "GSM5B09", DisplayIndex = -1, Active = true, Primary = true, IsVirtual = false },
                };

                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.KeepVirtualPreferPhysicalPrimary,
                    preferPhysicalPrimary: true,
                    fallbackAutoRemove: false,
                    isSuspended: false,
                    allDisplays: displays,
                    trackedFallbackIndex: -1);

                AssertEqual(PolicyAction.None, d.Action, "Action");
            });

            Test("Normal: AutoRemove mode removes tracked fallback display when physical returns", () =>
            {
                var displays = new List<DisplaySnapshot>
                {
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY1", DisplayName = "PSCCDD0", DisplayIndex = 0, Active = true, Primary = true, IsVirtual = true },
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY2", DisplayName = "DEL41A2", DisplayIndex = -1, Active = true, Primary = false, IsVirtual = false },
                };

                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.RemoveVirtualWhenPhysicalPresent,
                    preferPhysicalPrimary: true,
                    fallbackAutoRemove: true,
                    isSuspended: false,
                    allDisplays: displays,
                    trackedFallbackIndex: 0);

                AssertEqual(PolicyAction.RemoveFallbackVirtual, d.Action, "Action");
                AssertEqual(0, d.TargetDriverIndex, "TargetDriverIndex");
            });

            Test("Normal: AutoRemove mode still promotes physical primary when virtual display is user-added", () =>
            {
                var displays = new List<DisplaySnapshot>
                {
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY1", DisplayName = "PSCCDD0", DisplayIndex = 0, Active = true, Primary = true, IsVirtual = true },
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY2", DisplayName = "DEL41A2", DisplayIndex = -1, Active = true, Primary = false, IsVirtual = false },
                };

                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.RemoveVirtualWhenPhysicalPresent,
                    preferPhysicalPrimary: true,
                    fallbackAutoRemove: true,
                    isSuspended: false,
                    allDisplays: displays,
                    trackedFallbackIndex: -1);

                AssertEqual(PolicyAction.SetPhysicalPrimary, d.Action, "Action");
                AssertEqual(@"\\.\DISPLAY2", d.TargetDeviceName, "TargetDeviceName");
            });

            // 2. Missing / empty cases
            Test("Missing: Headless (empty list) triggers AddFallbackVirtual", () =>
            {
                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.KeepVirtualPreferPhysicalPrimary,
                    preferPhysicalPrimary: true,
                    fallbackAutoRemove: false,
                    isSuspended: false,
                    allDisplays: new List<DisplaySnapshot>(),
                    trackedFallbackIndex: -1);

                AssertEqual(PolicyAction.AddFallbackVirtual, d.Action, "Action");
            });

            Test("Missing: Null display list returns None safely", () =>
            {
                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.KeepVirtualPreferPhysicalPrimary,
                    preferPhysicalPrimary: true,
                    fallbackAutoRemove: true,
                    isSuspended: false,
                    allDisplays: null,
                    trackedFallbackIndex: 0);

                AssertEqual(PolicyAction.None, d.Action, "Action");
            });

            // 3. Corrupted / malformed / inactive entries
            Test("Corrupted: Null entries, blank DeviceName, and inactive physical monitors are ignored", () =>
            {
                var displays = new List<DisplaySnapshot>
                {
                    null,
                    new DisplaySnapshot { DeviceName = "", DisplayName = "BAD0001", Active = true, Primary = false, IsVirtual = false },
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY2", DisplayName = "OFFLINE", Active = false, Primary = false, IsVirtual = false },
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY1", DisplayName = "PSCCDD0", DisplayIndex = 0, Active = true, Primary = true, IsVirtual = true },
                };

                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.KeepVirtualPreferPhysicalPrimary,
                    preferPhysicalPrimary: true,
                    fallbackAutoRemove: false,
                    isSuspended: false,
                    allDisplays: displays,
                    trackedFallbackIndex: -1);

                AssertEqual(PolicyAction.None, d.Action, "Action");
            });

            // 4. Disallowed / suspended / out-of-range states
            Test("Disallowed: Suspended state blocks all policy actions", () =>
            {
                var displays = new List<DisplaySnapshot>
                {
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY1", DisplayName = "PSCCDD0", DisplayIndex = 0, Active = true, Primary = true, IsVirtual = true },
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY2", DisplayName = "DEL41A2", DisplayIndex = -1, Active = true, Primary = false, IsVirtual = false },
                };

                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.KeepVirtualPreferPhysicalPrimary,
                    preferPhysicalPrimary: true,
                    fallbackAutoRemove: true,
                    isSuspended: true,
                    allDisplays: displays,
                    trackedFallbackIndex: 0);

                AssertEqual(PolicyAction.None, d.Action, "Action");
            });

            Test("Disallowed: Both switches disabled returns None even when headless", () =>
            {
                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.KeepVirtualPreferPhysicalPrimary,
                    preferPhysicalPrimary: false,
                    fallbackAutoRemove: false,
                    isSuspended: false,
                    allDisplays: new List<DisplaySnapshot>(),
                    trackedFallbackIndex: -1);

                AssertEqual(PolicyAction.None, d.Action, "Action");
            });

            Test("Invalid input: Stale out-of-range trackedFallbackIndex does not remove unrelated display", () =>
            {
                var displays = new List<DisplaySnapshot>
                {
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY1", DisplayName = "PSCCDD0", DisplayIndex = 0, Active = true, Primary = false, IsVirtual = true },
                    new DisplaySnapshot { DeviceName = @"\\.\DISPLAY2", DisplayName = "DEL41A2", DisplayIndex = -1, Active = true, Primary = true, IsVirtual = false },
                };

                var d = PhysicalDisplayPolicy.Evaluate(
                    PhysicalDisplayMode.RemoveVirtualWhenPhysicalPresent,
                    preferPhysicalPrimary: true,
                    fallbackAutoRemove: true,
                    isSuspended: false,
                    allDisplays: displays,
                    trackedFallbackIndex: 99);

                AssertEqual(PolicyAction.None, d.Action, "Action");
            });

            Console.WriteLine("Summary: {0} passed, {1} failed", _passed, _failed);
            return _failed == 0 ? 0 : 1;
        }

        static void Test(string name, Action body)
        {
            try
            {
                body();
                _passed++;
                Console.WriteLine("  [PASS] " + name);
            }
            catch (Exception ex)
            {
                _failed++;
                Console.Error.WriteLine("  [FAIL] " + name + " -> " + ex.Message);
            }
        }

        static void AssertEqual<T>(T expected, T actual, string label)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception($"{label}: expected '{expected}', got '{actual}'");
        }
    }
}
