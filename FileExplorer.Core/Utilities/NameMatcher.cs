using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace FileExplorer.Core.Utilities;

public sealed class NameMatcher
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly char[] SpecialCharacters = ['*', '?', '^', '$', '[', ']', '{', '}', '(', ')', '|', '+', '\\'];

    private readonly string _text;
    private readonly string? _wildcard;
    private readonly Regex? _regex;

    private NameMatcher(string text, string? wildcard, Regex? regex)
    {
        _text = text;
        _wildcard = wildcard;
        _regex = regex;
    }

    public static bool IsPlainText(string pattern)
    {
        return pattern.IndexOfAny(SpecialCharacters) < 0;
    }

    public static NameMatcher Create(string pattern)
    {
        if (IsPlainText(pattern))
        {
            return new(pattern, null, null);
        }

        bool hasWildcard = pattern.IndexOfAny(['*', '?']) >= 0;
        if (hasWildcard && IsPlainText(pattern.Replace("*", "").Replace("?", "")) && !pattern.Contains(".*"))
        {
            return new(pattern, pattern, null);
        }

        try
        {
            return new(pattern, null, new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout));
        }
        catch (ArgumentException)
        {
            return new(pattern, hasWildcard ? pattern.Replace("\\", "\\\\") : null, null);
        }
    }

    public bool IsMatch(ReadOnlySpan<char> name)
    {
        if (_wildcard != null)
        {
            return FileSystemName.MatchesSimpleExpression(_wildcard, name);
        }

        if (name.Contains(_text, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_regex == null)
        {
            return false;
        }

        try
        {
            return _regex.IsMatch(name);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
