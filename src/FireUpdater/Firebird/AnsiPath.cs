using System.Runtime.InteropServices;
using System.Text;

namespace FireUpdater.Firebird;

/// <summary>Firebird's tools take file names and logins in the Windows ANSI code page, so others would be mangled.</summary>
internal static partial class AnsiPath
{
    [LibraryImport("kernel32")]
    public static partial uint GetACP();

    /// <summary>Null when some letter is not in the code page.</summary>
    public static byte[]? TryEncode(string text)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try { return Encoding.GetEncoding((int)GetACP(), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetBytes(text); }
        catch (EncoderFallbackException) { return null; }
    }

    /// <summary>Only a path on a server can fail here: files are copied to a folder with a usable name first.</summary>
    public static byte[] Encode(string path) => TryEncode(path) ??
        throw new UserException($"This Windows cannot pass on these letters to a server: {path}", "Give the database an alias on the server, in its databases.conf (aliases.conf up to 2.5), and use SERVER:ALIAS.");

    public static byte[] EncodeLogin(string userOrPassword) => TryEncode(userOrPassword) ??
        throw new UserException("The user name or password has letters that this Windows cannot pass on to Firebird.", "Use another user, or a password with plain letters.");
}
