using System.Runtime.InteropServices;
using System.Text;

namespace FireUpdater.Firebird;

/// <summary>Firebird's tools take file names and logins in the Windows ANSI code page, so others would be mangled.</summary>
internal static partial class AnsiPath
{
    [LibraryImport("kernel32")]
    private static partial uint GetACP();

    /// <summary>Null when some letter is not in the code page.</summary>
    public static byte[]? TryEncode(string text)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try { return Encoding.GetEncoding((int)GetACP(), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetBytes(text); }
        catch (EncoderFallbackException) { return null; }
    }

    public static byte[] Encode(string path) => TryEncode(path) ??
        throw new UserException($"Firebird cannot open a path with these characters: {path}", "Use --work with a folder whose name has only plain letters.");

    public static byte[] EncodeLogin(string userOrPassword) => TryEncode(userOrPassword) ??
        throw new UserException("The user name or password has letters that this Windows cannot pass on to Firebird.", "Use another user, or a password with plain letters.");
}
