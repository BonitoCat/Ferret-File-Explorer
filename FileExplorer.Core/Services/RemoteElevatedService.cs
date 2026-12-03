using System.Diagnostics;
using FileExplorer.Core.Utilities;
using LoggerLib;

namespace FileExplorer.Core.Services;

public sealed record RemoteTarget(string Host, string User, int Port, string MountRoot)
{
    public string Account => User.Length > 0 ? $"{User}@{Host}" : Host;
}

public sealed record RemoteSession(RemoteTarget Target, string? LoginPassword, string? SudoPassword);

public static class RemoteElevatedService
{
    private const int SshFailure = 255;

    private static readonly string[] WrongPasswordMarkers = ["incorrect", "try again", "no password was provided", "authentication failed"];

    public static bool Supports(string? path)
    {
        return OperatingSystem.IsLinux() && GetTarget(path) != null;
    }

    public static RemoteTarget? GetTarget(string? path)
    {
        if (string.IsNullOrEmpty(path) || !GvfsPath.TryGetMountRoot(path, out string mountRoot))
        {
            return null;
        }

        string? uriText = GvfsPath.ToUri(mountRoot);
        if (uriText == null || !Uri.TryCreate(uriText, UriKind.Absolute, out Uri? uri) || uri.Scheme != "sftp")
        {
            return null;
        }

        return new(uri.IdnHost, Uri.UnescapeDataString(uri.UserInfo), uri.Port, mountRoot);
    }

    public static string GetSide(string path)
    {
        return GvfsPath.TryGetMountRoot(path, out string mountRoot) ? mountRoot : "";
    }

    public static string? GetCommonSide(IEnumerable<string> paths)
    {
        List<string> sides = paths.Select(GetSide).Distinct(StringComparer.Ordinal).Take(2).ToList();
        return sides.Count == 1 ? sides[0] : null;
    }

    public static async Task<ElevatedResult> VerifyAsync(RemoteSession session, CancellationToken token = default)
    {
        (ElevatedResult result, _) = await ExecuteAsync(session, ":", [], token);
        return result;
    }

    public static async Task<ElevatedResult> RunAsync(RemoteSession session, ElevatedScript script, CancellationToken token = default)
    {
        if (script.IsEmpty)
        {
            return new(ElevatedStatus.Success, "");
        }

        string mountRoot = session.Target.MountRoot;
        if (script.Arguments.Any(argument => GetSide(argument) != mountRoot))
        {
            return new(ElevatedStatus.Failed, "Paths are not on the same server");
        }

        List<string> arguments = script.Arguments.Select(argument => ToRemotePath(argument, mountRoot)).ToList();
        (ElevatedResult result, _) = await ExecuteAsync(session, script.Script, arguments, token);
        _ = Logger.LogI($"Remote file operation finished: {result.Status}");
        return result;
    }

    public static async Task<(string? Path, string Error)> CreateStagingAsync(RemoteSession session, CancellationToken token = default)
    {
        RemoteSession unprivileged = session with { LoginPassword = session.LoginPassword ?? session.SudoPassword, SudoPassword = null };
        (ElevatedResult result, string output) = await ExecuteAsync(unprivileged, "mktemp -d /tmp/.ferret-XXXXXXXXXX", [], token);
        string? remotePath = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(line => line.StartsWith("/tmp/.ferret-", StringComparison.Ordinal));
        return result.IsSuccess && remotePath != null ? (session.Target.MountRoot + remotePath, "") : (null, result.Error);
    }

    private static string ToRemotePath(string path, string mountRoot)
    {
        string remotePath = path[mountRoot.Length..];
        return remotePath.Length == 0 ? "/" : remotePath;
    }

    private static async Task<(ElevatedResult Result, string Output)> ExecuteAsync(RemoteSession session, string script, IReadOnlyList<string> arguments, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();

            using Process? process = Process.Start(CreateStartInfo(session, script, arguments));
            if (process == null)
            {
                return (new(ElevatedStatus.Failed, ""), "");
            }

            await using CancellationTokenRegistration registration = token.Register(() => ProcessUtils.TryKillTree(process));
            Task<string> outputTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await SendPasswordAsync(process, session.SudoPassword);
            await process.WaitForExitAsync(CancellationToken.None);
            string output = await outputTask;
            string error = await errorTask;
            token.ThrowIfCancellationRequested();

            return (CreateResult(process.ExitCode, error, session.SudoPassword != null), output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (new(ElevatedStatus.Failed, ex.Message), "");
        }
    }

    private static ProcessStartInfo CreateStartInfo(RemoteSession session, string script, IReadOnlyList<string> arguments)
    {
        ProcessStartInfo psi = new()
        {
            FileName = "ssh",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-T");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=15");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("NumberOfPasswordPrompts=1");

        string? loginPassword = session.LoginPassword ?? session.SudoPassword;
        string? askPass = loginPassword == null ? null : SshAskPass.GetScriptPath();
        if (askPass == null)
        {
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add("BatchMode=yes");
        }
        else
        {
            foreach (KeyValuePair<string, string> variable in SshAskPass.GetEnvironment(askPass, loginPassword!))
            {
                psi.Environment[variable.Key] = variable.Value;
            }
        }

        if (session.Target.Port > 0)
        {
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(session.Target.Port.ToString());
        }

        List<string> command = ["env", "LC_ALL=C"];
        if (session.SudoPassword != null)
        {
            command.AddRange(["sudo", "-S", "-p", ""]);
        }

        command.AddRange(["/bin/sh", "-c", script, "ferret"]);
        command.AddRange(arguments);

        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(session.Target.Account);
        psi.ArgumentList.Add(string.Join(' ', command.Select(QuoteForShell)));
        return psi;
    }

    private static ElevatedResult CreateResult(int exitCode, string error, bool usesSudo)
    {
        if (exitCode == 0)
        {
            return new(ElevatedStatus.Success, "");
        }

        string message = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        if (exitCode == SshFailure)
        {
            return new(ElevatedStatus.Failed, message.Length == 0 ? "ssh connection failed" : message);
        }

        bool isWrongPassword = usesSudo && message.StartsWith("sudo", StringComparison.Ordinal) && WrongPasswordMarkers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));
        return new(isWrongPassword ? ElevatedStatus.WrongPassword : ElevatedStatus.Failed, message);
    }

    private static async Task SendPasswordAsync(Process process, string? password)
    {
        try
        {
            if (password != null)
            {
                await process.StandardInput.WriteAsync(password + "\n");
            }

            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }
    }

    private static string QuoteForShell(string value)
    {
        return "'" + value.Replace("'", "'\\''") + "'";
    }
}
