using System.Text;

namespace DVDMaker;

public static class Subtitles
{
    /// <summary>
    /// Read a subtitle file and decode it to a string. Detects a BOM, then strict UTF-8, then falls
    /// back to legacy Central-European Windows-1250 (this app's PAL/Croatian audience). Using the OS
    /// ANSI code page instead would be 1252 on most installs and would corrupt exactly the Croatian
    /// letters č/ć/š/ž/đ; cp1250 also matches cp1252 for the common Western accents, so it's the safer
    /// single default. CodePagesEncodingProvider is registered in Program.Main, so cp1250 resolves.
    /// </summary>
    public static string ReadTextDetect(string subPath)
    {
        var bytes = File.ReadAllBytes(subPath);

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1250).GetString(bytes);
        }
    }
}
