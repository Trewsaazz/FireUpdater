using System.Runtime.InteropServices;
using System.Text;

namespace FireUpdater.Firebird;

/// <summary>Firebird's tools take file names in the Windows ANSI code page, so a name outside it would be mangled.</summary>
internal static partial class AnsiPath
{
    [LibraryImport("kernel32")]
    private static partial uint GetACP();

    public static byte[] Encode(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            return Encoding.GetEncoding((int)GetACP(), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetBytes(path);
        }
        catch (EncoderFallbackException)
        {
            throw new UserException($"Firebird cannot open a path with these characters: {path}", "Use --work with a folder whose name has only plain letters.");
        }
    }
}
