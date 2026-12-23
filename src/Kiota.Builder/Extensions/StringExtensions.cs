using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Kiota.Builder.Extensions;

public static partial class StringExtensions
{
    private const int MaxStackLimit = 1024;

    public static string ToFirstCharacterLowerCase(this string? input)
        => string.IsNullOrEmpty(input) ? string.Empty : char.ToLowerInvariant(input[0]) + input[1..];
    public static string ToFirstCharacterUpperCase(this string? input)
        => string.IsNullOrEmpty(input) ? string.Empty : char.ToUpperInvariant(input[0]) + input[1..];

    private static readonly char[] defaultSeparators = ['-'];
    /// <summary>
    /// Converts a string delimited by a symbol to camel case, conserving the casing for the first character
    /// </summary>
    /// <param name="input"></param>
    /// <param name="separators"></param>
    /// <returns>A camel case string with the original casing for the first character</returns>
    public static string ToOriginalCamelCase(this string? input, params char[] separators) => ToInternalCamelCase(input, separators, normalizeFirstCharacter: false);

    /// <summary>
    /// Converts a string delimited by a symbol to camel case
    /// </summary>
    /// <param name="input">The input string</param>
    /// <param name="separators">The delimiters to use when converting to camel case. If none is given, defaults to '-'</param>
    /// <returns>A camel case string</returns>
    public static string ToCamelCase(this string? input, params char[] separators) => ToInternalCamelCase(input, separators);

    /// <summary>
    /// Converts a string delimited by a symbol to pascal case
    /// </summary>
    /// <param name="input"></param>
    /// <param name="separators"></param>
    /// <returns>A pascal case string</returns>
    public static string ToPascalCase(this string? input, params char[] separators) => ToInternalCamelCase(input, separators, true);

    private static string ToInternalCamelCase(string? input, char[] separators, bool firstCharacterUpperCase = false, bool normalizeFirstCharacter = true)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        if (separators is null || separators.Length == 0) separators = defaultSeparators;
        var chunks = input.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        if (chunks.Length == 0) return string.Empty;
        return ((normalizeFirstCharacter, firstCharacterUpperCase) switch
        {
            (false, _) => chunks[0],
            (true, true) => chunks[0].ToFirstCharacterUpperCase(),
            (true, false) => chunks[0].ToFirstCharacterLowerCase()
        }) +
                string.Join(string.Empty, chunks.Skip(1).Select(ToFirstCharacterUpperCase));
    }

    public static string ReplaceValueIdentifier(this string? original) =>
        string.IsNullOrEmpty(original) ? string.Empty : original.Replace("$value", "Content", StringComparison.Ordinal);
    public static string TrimQuotes(this string? original) =>
        string.IsNullOrEmpty(original) ? string.Empty : original.Trim('\'', '"');

    /// <summary>
    /// Shortens a file name to the maximum allowed length on the file system using a hash to avoid collisions
    /// </summary>
    /// <param name="name">The file name to shorten</param>
    /// <param name="length">The maximum length of the file name. Default 251 = 255 - .ext</param>
    public static string ShortenFileName(this string name, int length = 251) =>
#pragma warning disable CA1308
        (!string.IsNullOrEmpty(name) && name.Length > length) ? HashString(name).ToLowerInvariant() : name;
#pragma warning restore CA1308

    // 200 keeps the shortened name well below the 255 file-system per-component limit (NAME_MAX),
    // leaving room for extensions and language-specific suffixes that path segmenters and compilers
    // append (e.g. ".java" plus nested-class suffixes like "$GetQueryParameters.class", or the extra
    // underscores Python introduces when converting names to snake_case file names).
    private const int DefaultMaxNameSegmentLength = 200;
    private const int HashSuffixLength = 8;
    /// <summary>
    /// Shortens a name segment to the specified maximum length by truncating and appending a short hash suffix.
    /// Preserves human readability by keeping the first part of the original name.
    /// </summary>
    /// <param name="name">The name to potentially shorten</param>
    /// <param name="maxLength">The maximum allowed length. Default is 200.</param>
    /// <returns>The original name if within limits, or a truncated name with hash suffix for uniqueness</returns>
    public static string ShortenNameSegment(this string name, int maxLength = DefaultMaxNameSegmentLength)
    {
        if (string.IsNullOrEmpty(name) || name.Length <= maxLength)
            return name;
        var prefixLength = maxLength - HashSuffixLength - 1; // -1 for the underscore separator
#pragma warning disable CA1308
        var hashSuffix = HashString(name).ToLowerInvariant()[..HashSuffixLength];
#pragma warning restore CA1308
        return $"{name[..prefixLength]}_{hashSuffix}";
    }

    public static string EscapeSuffix(this string? name, HashSet<string> specialFileNameSuffixes, char separator = '_')
    {
        ArgumentNullException.ThrowIfNull(specialFileNameSuffixes);
        if (string.IsNullOrEmpty(name)) return string.Empty;

        var last = name.Split(separator)[^1];
        return specialFileNameSuffixes.Contains(last) ? $"{name}_escaped" : name;
    }

    public static string ToSnakeCase(this string? name, char separator = '_')
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;

        var nameSpan = name.AsSpan();
        var indexOfLess = nameSpan.IndexOf('<');
        if (indexOfLess >= 0)
        {
            nameSpan = nameSpan[..indexOfLess];
        }

        static int CountNecessaryNewSeparators(ReadOnlySpan<char> span)
        {
            int count = 0;
            for (var i = 1; i < span.Length; i++)
            {
                if (char.IsUpper(span[i]) && span[i - 1] is not '_' and not '-')
                {
                    count++;
                }
            }

            return count;
        }

        var newStringLength = nameSpan.Length + CountNecessaryNewSeparators(nameSpan);
        Span<char> span = Encoding.UTF8.GetMaxByteCount(newStringLength) <= MaxStackLimit ? stackalloc char[newStringLength] : new char[newStringLength];
        var current = nameSpan[0];
        span[0] = char.ToLowerInvariant(current);
        var counter = 1;
        for (int i = 1; i < nameSpan.Length; i++)
        {
            current = nameSpan[i];
            if (current == '-')
            {
                if (!char.IsUpper(nameSpan[i + 1])) span[counter++] = separator;
            }
            else if (char.IsUpper(current))
            {
                if (nameSpan[i - 1] != '_') span[counter++] = separator;
                span[counter++] = char.ToLowerInvariant(current);
            }
            else
            {
                span[counter++] = current;
            }
        }

        return new string(span);
    }

    public static string NormalizeNameSpaceName(this string? original, string delimiter) =>
        string.IsNullOrEmpty(original) ?
            string.Empty :
            original.Split('.').Select(x => x.ToFirstCharacterUpperCase()).Aggregate((z, y) => z + delimiter + y);
    private static readonly ThreadLocal<HashAlgorithm> sha = new(SHA256.Create); // getting safe handle null exception from BCrypt on concurrent multi-threaded access
    public static string GetNamespaceImportSymbol(this string? importName, string prefix = "i")
    {
        if (string.IsNullOrEmpty(importName)) return string.Empty;
#pragma warning disable CA1308
        return prefix + HashString(importName).ToLowerInvariant();
#pragma warning restore CA1308
    }
    internal static string HashString(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var hash = (sha.Value ?? throw new InvalidOperationException("unable to get hash algorithm")).ComputeHash(Encoding.UTF8.GetBytes(input));
        return hash.Select(static b => b.ToString("x2", CultureInfo.InvariantCulture)).Aggregate(static (x, y) => x + y);
    }
    /// <summary>
    /// For Php strings, having double quotes around strings might cause an issue
    /// if the string contains valid variable name.
    /// For example $variable = "$value" will try too set the value of
    /// $variable to the variable named $value rather than the string '$value'
    /// around quotes as expected.
    /// </summary>
    /// <param name="current"></param>
    public static string ReplaceDoubleQuoteWithSingleQuote(this string? current)
    {
        if (string.IsNullOrEmpty(current)) return string.Empty;
        if (!current.StartsWith('"')) return current;
        var builder = new StringBuilder(current.Length);
        builder.Append('\'');
        for (var i = 1; i < current.Length; i++)
        {
            var character = current[i];
            if (i == current.Length - 1 && character == '"')
                break;
            switch (character)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\'':
                    builder.Append("\\'");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\0':
                    builder.Append("\\0");
                    break;
                default:
                    if (char.IsControl(character))
                        builder.Append(@"\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        builder.Append(character);
                    break;
            }
        }
        builder.Append('\'');
        return builder.ToString();
    }

    public static string ReplaceDotsWithSlashInNamespaces(this string? namespaced)
    {
        if (string.IsNullOrEmpty(namespaced)) return string.Empty;
        var parts = namespaced.Split('.');
        return string.Join('\\', parts.Select(ToFirstCharacterUpperCase)).Trim('\\');
    }
    ///<summary>
    /// Cleanup regex that removes all special characters from ASCII 0-127
    ///</summary>
    [GeneratedRegex(@"[""\s!#$%&'()*,./:;<=>?@\[\]\\^`’{}|~-](?<followingLetter>\w)?", RegexOptions.Singleline, 500)]
    private static partial Regex propertyCleanupRegex();
    private const string CleanupGroupName = "followingLetter";
    public static string CleanupSymbolName(this string? original)
    {
        if (string.IsNullOrEmpty(original)) return string.Empty;

        string result = NormalizeSymbolsBeforeCleanup(original);

        result = result.TrimStart('_');
        result = propertyCleanupRegex().Replace(result,
                                static x => x.Groups.Keys.Contains(CleanupGroupName) ?
                                                x.Groups[CleanupGroupName].Value.ToFirstCharacterUpperCase() :
                                                string.Empty); //strip out any invalid characters, and replace any following one by its uppercase version

        if (result.Length != 0 && int.TryParse(result.AsSpan(0, 1), out var _)) // in most languages a number or starting with a number is not a valid symbol name
            result = NumbersSpellingRegex().Replace(result, static x => x.Groups["number"]
                                                                    .Value
                                                                    .Select(static x => SpelledOutNumbers[x])
                                                                    .Aggregate(static (z, y) => z + y));

        result = NormalizeSymbolsAfterCleanup(result);

        // if the result is empty but the original wasn't, it only contained symbols which have been removed.
        // So try to return a non empty string by replacing the symbols with words
        if (string.IsNullOrEmpty(result) && !string.IsNullOrEmpty(original))
        {
            result = SpelledOutSymbols.Where(symbol => original.Contains(symbol.Key, StringComparison.OrdinalIgnoreCase))
                                      .Aggregate(original, (current, symbol) => current.Replace(symbol.Key.ToString(), symbol.Value, StringComparison.OrdinalIgnoreCase));
        }

        return result;
    }
    [GeneratedRegex(@"^(?<number>\d+)", RegexOptions.Singleline, 500)]
    private static partial Regex NumbersSpellingRegex();
    private static readonly Dictionary<char, string> SpelledOutNumbers = new() {
        {'0', "Zero"},
        {'1', "One"},
        {'2', "Two"},
        {'3', "Three"},
        {'4', "Four"},
        {'5', "Five"},
        {'6', "Six"},
        {'7', "Seven"},
        {'8', "Eight"},
        {'9', "Nine"},
    };

    private static readonly Dictionary<char, string> SpelledOutSymbols = new() {
        {'!', "Exclamation"},
        {'"', "DoubleQuote"},
        {'#', "Pound"},
        {'$', "Dollar"},
        {'%', "Percent"},
        {'&', "Ampersand"},
        {'\'', "Apostrophe"},
        {'(', "LeftParenthesis"},
        {')', "RightParenthesis"},
        {'*', "Asterisk"},
        {'+', "Plus"},
        {',', "Comma"},
        {'-', "Hyphen"},
        {'_', "Underscore"},
        {'.', "Period"},
        {'/', "Slash"},
        {'\\', "BackSlash"},
        {':', "Colon"},
        {';', "SemiColon"},
        {'<', "LessThan"},
        {'=', "Equal"},
        {'>', "GreaterThan"},
        {'?', "QuestionMark"},
        {'~', "Tilde" },
        {'@', "At"}
    };

    /// <summary>
    /// Normalizing logic for custom symbols handling before cleanup
    /// </summary>
    /// <param name="original">The original string</param>
    /// <returns></returns>
    private static string NormalizeSymbolsBeforeCleanup(string original)
    {
        var result = original;
        if (result.StartsWith('-'))
        {
            result = string.Concat("minus_", result.AsSpan(1));
        }

        if (result.Contains('+', StringComparison.OrdinalIgnoreCase))
        {
            result = result.Replace("+", "_plus_", StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }
    /// <summary>
    /// Normalizing logic for custom symbols handling after cleanup
    /// </summary>
    /// <param name="original">The original string</param>
    /// <returns></returns>
    private static string NormalizeSymbolsAfterCleanup(string original)
    {
        var result = original;
        if (result.EndsWith("minus_", StringComparison.Ordinal))
        {
            result = result[..^1];
        }
        if (result.StartsWith("_plus", StringComparison.Ordinal))
        {
            result = result[1..];
        }
        if (result.EndsWith("plus_", StringComparison.Ordinal))
        {
            result = result[..^1];
        }

        return result;
    }
    /// <summary>
    /// Cleanup the XML string
    /// </summary>
    /// <param name="original">The original string</param>
    /// <returns></returns>
    public static string CleanupXMLString(this string? original)
        => SecurityElement.Escape(original) ?? string.Empty;

    /// <summary>
    /// Neutralizes block comment delimiters (<c>/*</c> and <c>*/</c>) in schema-derived text so it
    /// cannot break out of a generated block/doc comment. The delimiters are <b>replaced</b> (not
    /// deleted): deleting a two-character sequence lets the surrounding characters join back into a
    /// new delimiter (e.g. <c>**//</c> collapses to <c>*/</c>). Replacing with a spaced variant
    /// guarantees no residual <c>*/</c> can re-form.
    /// </summary>
    /// <param name="original">The original string.</param>
    /// <returns>The string with block comment delimiters neutralized.</returns>
    public static string NeutralizeBlockCommentDelimiters(this string? original)
        => string.IsNullOrEmpty(original) ? string.Empty :
            original.Replace("/*", "//*", StringComparison.Ordinal)
                .Replace("*/", "* /", StringComparison.Ordinal);

    /// <summary>
    /// Checks if 2 strings are equal, case insensitive
    /// </summary>
    /// <param name="a">The first or current string</param>
    /// <param name="b">The second string</param>
    /// <returns></returns>
    public static bool EqualsIgnoreCase(this string? a, string? b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static string TrimSuffix(this string s, string suffix, StringComparison stringComparison = StringComparison.Ordinal) =>
        !string.IsNullOrEmpty(s) && !string.IsNullOrEmpty(suffix) && s.EndsWith(suffix, stringComparison) ? s[..^suffix.Length] : s;
    public static string GetFileExtension(this string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        return Path.GetExtension(path).TrimStart('.');
    }
    public static string NormalizePathSeparators(this string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        if (Path.DirectorySeparatorChar != '/') return path.Replace(Path.DirectorySeparatorChar, '/');
        return path;
    }

    /// <summary>
    /// Whether the header name can be written to a request as is: a valid HTTP token which
    /// does not start with #, which .http files read as a comment or a request separator.
    /// </summary>
    public static bool IsSafeHttpHeaderName(this string? name) =>
        !string.IsNullOrEmpty(name) && !name.StartsWith('#') && name.All(static c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal));
}
