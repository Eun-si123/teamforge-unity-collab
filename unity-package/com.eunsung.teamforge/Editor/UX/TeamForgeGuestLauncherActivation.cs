using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace EunSung.TeamForge
{
    internal static class TeamForgeGuestLauncherActivation
    {
        // Match the existing local Windows Guest Launcher startup gate. This
        // open-only notification sends no Invite, access code, or Project data.
        private const string GuestLauncherActivationEvent = @"Local\TeamForge.Launcher.Guest-v1.Activate";

        internal static bool TryActivateExistingGuestLauncher(bool isWindowsEditor) =>
            isWindowsEditor && TrySetExistingLauncherEvent(GuestLauncherActivationEvent);

        internal static bool TrySetExistingLauncherEvent(string eventName)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return false;
            try
            {
                if (!EventWaitHandle.TryOpenExisting(eventName, out var activation))
                    return false;
                using (activation)
                    return activation.Set();
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException ||
                exception is WaitHandleCannotBeOpenedException ||
                exception is System.IO.IOException ||
                exception is PlatformNotSupportedException ||
                exception is System.Security.SecurityException)
            {
                return false;
            }
        }
    }
}
