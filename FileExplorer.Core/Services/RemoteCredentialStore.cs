namespace FileExplorer.Core.Services;

public static class RemoteCredentialStore
{
    private static readonly CredentialService Credentials = new();

    public static void Remember(string uri, string? password)
    {
        string? key = GetKey(uri);
        if (key == null || string.IsNullOrEmpty(password))
        {
            return;
        }

        try
        {
            Credentials.StoreCredential(key, password);
        }
        catch
        {
        }
    }

    public static string? Lookup(string uri)
    {
        string? key = GetKey(uri);
        if (key == null)
        {
            return null;
        }

        try
        {
            string? password = Credentials.GetCredential(key);
            return string.IsNullOrEmpty(password) ? null : password;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetKey(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) || string.IsNullOrEmpty(parsed.Host))
        {
            return null;
        }

        string user = Uri.UnescapeDataString(parsed.UserInfo);
        return $"fe:remote:{parsed.Scheme.ToLowerInvariant()}://{user}@{parsed.IdnHost.ToLowerInvariant()}";
    }
}
