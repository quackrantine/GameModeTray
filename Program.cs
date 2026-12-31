namespace GameModeTray;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // CLI mode: talk to the running tray app (or run a dev helper) and exit.
        if (args.Length > 0 && CliCommands.IsCommand(args[0]))
        {
            NativeMethods.AttachConsole(NativeMethods.ATTACH_PARENT_PROCESS);
            return CliCommands.Run(args);
        }

        using var mutex = new Mutex(true, @"Local\GameModeTray.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            // Already running: launching the exe again simply brings up Settings.
            CliCommands.SendQuiet("settings");
            return 0;
        }

        ApplicationConfiguration.Initialize();

        var store = new ConfigStore();
        var config = store.LoadConfig();
        var controller = new ModeController(store, config);
        using var tray = new TrayApplication(store, controller);
        Application.Run(tray);
        return 0;
    }
}
