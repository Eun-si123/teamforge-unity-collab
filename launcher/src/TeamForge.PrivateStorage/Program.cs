using TeamForge.Launcher.Core;

// No interactive shell, command-line paths, public socket or stdout diagnostics.
// This product helper operates only on the parent's bounded private pipe.
return WindowsPrivateStorageProtocol.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
