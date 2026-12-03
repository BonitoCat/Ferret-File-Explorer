namespace FileExplorer.Core.Utilities;

public static class SshAskPass
{
    public const string PasswordVariable = "FE_REMOTE_PASSWORD";

    private const string Script = "#!/bin/sh\ncase \"$1\" in\n    *assword*|*ASSWORD*) printf '%s\\n' \"$FE_REMOTE_PASSWORD\" ;;\n    *) exit 1 ;;\nesac\n";

    public static string? GetScriptPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            string path = AppPaths.GetDataPath("ssh-askpass.sh");
            if (!File.Exists(path) || File.ReadAllText(path) != Script)
            {
                File.WriteAllText(path, Script);
            }

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
        catch
        {
            return null;
        }
    }

    public static Dictionary<string, string> GetEnvironment(string scriptPath, string password)
    {
        return new(StringComparer.Ordinal)
        {
            ["SSH_ASKPASS"] = scriptPath,
            ["SSH_ASKPASS_REQUIRE"] = "force",
            [PasswordVariable] = password,
        };
    }
}
