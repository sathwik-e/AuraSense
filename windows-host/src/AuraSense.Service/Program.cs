using System.ServiceProcess;

namespace AuraSense.Service;

internal sealed class AuraService : ServiceBase
{
    public const string Name = AuraSense.Core.ServicePipe.ServiceName;
    private readonly Broker _broker = new();

    public AuraService()
    {
        ServiceName = Name;
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
        CanStop = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args) => _broker.Start();
    protected override void OnStop() => _broker.Stop();
    protected override void OnShutdown() => _broker.Stop();

    protected override void OnSessionChange(SessionChangeDescription change) =>
        _broker.OnSessionChange(change.SessionId, change.Reason);
}

internal static class Program
{
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        if (args.Contains("--uninstall-cleanup"))
        {
            // Run by the uninstaller (elevated, as SYSTEM-equivalent admin): remove every account's stored
            // password, undo the lock-screen policy if AuraSense set it, and delete %ProgramData%\AuraSense.
            Cleanup.Run();
            return 0;
        }
        if (args.Contains("--console"))
        {
            // Debug mode (run from an elevated prompt as SYSTEM, e.g. with PsExec -s -i).
            var broker = new Broker();
            broker.Start();
            Console.WriteLine("AuraSense service running in console mode. Press Enter to stop.");
            Console.ReadLine();
            broker.Stop();
            return 0;
        }
        ServiceBase.Run(new AuraService());
        return 0;
    }
}

internal static class Cleanup
{
    public static void Run()
    {
        try
        {
            if (Directory.Exists(ServicePaths.Users))
            {
                foreach (var file in Directory.GetFiles(ServicePaths.Users, "S-*.json"))
                {
                    try { SecretVault.Delete(Path.GetFileNameWithoutExtension(file)); } catch (Exception) { }
                }
            }
            if (File.Exists(MachineSettings.LockScreenMarker)) MachineSettings.SkipLockScreen = false;
            Directory.Delete(ServicePaths.Root, recursive: true);
        }
        catch (Exception) { }
    }
}
