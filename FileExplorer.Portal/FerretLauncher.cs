using System.Diagnostics;

namespace FileExplorer.Portal;

public static class FerretLauncher
{
    public static void Start(string ferretPath, IEnumerable<string> arguments, string startupId)
    {
        ProcessStartInfo psi = new()
        {
            FileName = ferretPath,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        if (startupId.Length > 0)
        {
            psi.Environment["DESKTOP_STARTUP_ID"] = startupId;
            psi.Environment["XDG_ACTIVATION_TOKEN"] = startupId;
        }

        using Process? process = Process.Start(psi);
    }
}
