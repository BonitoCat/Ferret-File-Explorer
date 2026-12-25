using Tmds.DBus.Protocol;

namespace FileExplorer.Portal;

internal static class Program
{
    private const string PortalBusName = "org.freedesktop.impl.portal.desktop.ferret";
    private const string FileManagerFlag = "--file-manager";

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReleaseGracePeriod = TimeSpan.FromSeconds(1);

    public static async Task<int> Main(string[] args)
    {
        string? address = DBusAddress.Session;
        if (string.IsNullOrEmpty(address))
        {
            await Console.Error.WriteLineAsync("No D-Bus session bus available.");
            return 1;
        }

        string? ferret = PickerLauncher.FindPicker();
        if (ferret == null)
        {
            await Console.Error.WriteLineAsync("Could not find the ferret executable.");
            return 1;
        }

        using DBusConnection connection = new(address);
        await connection.ConnectAsync();

        if (args.Contains(FileManagerFlag))
        {
            return await RunFileManagerAsync(connection, ferret);
        }

        connection.AddMethodHandler(new FileChooserPortal(connection, new(ferret)));
        await connection.RequestNameAsync(PortalBusName, RequestNameOptions.Default);

        await connection.DisconnectedAsync();
        return 0;
    }

    // Runs separately from the file picker, so using that never takes "Show in folder" away from another file manager.
    private static async Task<int> RunFileManagerAsync(DBusConnection connection, string ferret)
    {
        FileManagerService service = new(ferret);
        connection.AddMethodHandler(service);
        if (!await connection.TryRequestNameAsync(FileManagerService.BusName, RequestNameOptions.Default))
        {
            await Console.Error.WriteLineAsync($"Another file manager already owns {FileManagerService.BusName}.");
            return 1;
        }

        // D-Bus starts the service again when it is needed. Not staying around lets a changed setting take effect.
        Task disconnected = connection.DisconnectedAsync();
        TimeSpan idle;
        while (!disconnected.IsCompleted && (idle = service.IdleTime) < IdleTimeout)
        {
            await Task.WhenAny(disconnected, Task.Delay(IdleTimeout - idle + TimeSpan.FromMilliseconds(50)));
        }

        if (!disconnected.IsCompleted)
        {
            // Requests sent before the name was released still arrive here.
            await connection.ReleaseNameAsync(FileManagerService.BusName);
            await Task.Delay(ReleaseGracePeriod);
        }

        return 0;
    }
}
