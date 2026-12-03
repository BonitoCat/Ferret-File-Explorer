using System;
using System.Threading.Tasks;
using FileExplorer.Core.Services;

namespace FileExplorer.Gui.Services;

public static class RemoteElevationPrompt
{
    private const int MaxAttempts = 3;

    public static async Task<(RemoteSession? Session, string? Error)> RequestAsync(string path, NetworkBookmarkService bookmarks, Func<string, Task<string?>>? prompt)
    {
        RemoteTarget? target = RemoteElevatedService.GetTarget(path);
        if (target == null || prompt == null)
        {
            return (null, null);
        }

        string? loginPassword = await Task.Run(() => bookmarks.FindPassword(path));
        string error = "";
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            string key = attempt == 0 ? "RemoteSudoPasswordPrompt" : "RemoteSudoPasswordRetry";
            string? sudoPassword = await prompt(LocalizationService.Format(key, target.Account));
            if (sudoPassword == null)
            {
                return (null, null);
            }

            RemoteSession session = new(target, loginPassword, sudoPassword);
            ElevatedResult result = await Task.Run(() => RemoteElevatedService.VerifyAsync(session));
            if (result.IsSuccess)
            {
                return (session, null);
            }

            error = result.Error;
            if (result.Status != ElevatedStatus.WrongPassword)
            {
                break;
            }
        }

        return (null, error);
    }
}
