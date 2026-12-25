using System.Text;
using Tmds.DBus.Protocol;

namespace FileExplorer.Portal;

public sealed class FileManagerService : IPathMethodHandler
{
    public const string BusName = "org.freedesktop.FileManager1";

    private const string InterfaceName = "org.freedesktop.FileManager1";

    private static readonly ReadOnlyMemory<byte> IntrospectionXml = Encoding.UTF8.GetBytes(
        """
        <interface name="org.freedesktop.FileManager1">
          <method name="ShowFolders">
            <arg type="as" name="URIs" direction="in"/>
            <arg type="s" name="StartupId" direction="in"/>
          </method>
          <method name="ShowItems">
            <arg type="as" name="URIs" direction="in"/>
            <arg type="s" name="StartupId" direction="in"/>
          </method>
          <method name="ShowItemProperties">
            <arg type="as" name="URIs" direction="in"/>
            <arg type="s" name="StartupId" direction="in"/>
          </method>
        </interface>
        """);

    private readonly string _ferretPath;
    private long _lastRequest = Environment.TickCount64;

    public FileManagerService(string ferretPath)
    {
        _ferretPath = ferretPath;
    }

    public string Path => "/org/freedesktop/FileManager1";

    public bool HandlesChildPaths => false;

    public TimeSpan IdleTime => TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastRequest));

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);

        if (context.IsDBusIntrospectRequest)
        {
            context.ReplyIntrospectXml([IntrospectionXml], ReadOnlySpan<string>.Empty);
            return ValueTask.CompletedTask;
        }

        Message request = context.Request;
        string? member = request.MemberAsString;
        if (request.InterfaceAsString != InterfaceName || request.SignatureAsString != "ass" || member is not ("ShowFolders" or "ShowItems" or "ShowItemProperties"))
        {
            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }

        Reader reader = request.GetBodyReader();
        string[] uris = reader.ReadArrayOfString().Where(u => !string.IsNullOrWhiteSpace(u)).ToArray();
        string startupId = reader.ReadString();

        try
        {
            foreach (string[] arguments in GetWindows(member, uris))
            {
                FerretLauncher.Start(_ferretPath, arguments, startupId);

                // A startup ID belongs to a single window.
                startupId = "";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            context.ReplyError("org.freedesktop.DBus.Error.Failed", ex.Message);
            return ValueTask.CompletedTask;
        }

        using MessageWriter writer = context.CreateReplyWriter("");
        context.Reply(writer.CreateMessage());
        return ValueTask.CompletedTask;
    }

    private static IEnumerable<string[]> GetWindows(string member, string[] uris)
    {
        if (member == "ShowFolders")
        {
            return uris.Distinct().Select(uri => new[] { uri });
        }

        string flag = member == "ShowItems" ? "--select" : "--properties";
        return uris.GroupBy(GetParent).Select(group => group.Prepend(flag).ToArray());
    }

    private static string GetParent(string uri)
    {
        string trimmed = uri.TrimEnd('/');
        return trimmed[..(trimmed.LastIndexOf('/') + 1)];
    }
}
