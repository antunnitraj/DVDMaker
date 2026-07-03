using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DVDMaker.Core.Platform;

/// <summary>Plays a short "done" sound when the ISO is finished. Best-effort, never throws.</summary>
public static class FinishSound
{
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundW(string? sound, IntPtr mod, uint flags);

    private const uint SND_FILENAME = 0x00020000;
    private const uint SND_ALIAS = 0x00010000;
    private const uint SND_ASYNC = 0x0001;

    public static void Play()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var tada = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", "tada.wav");
                if (File.Exists(tada)) PlaySoundW(tada, IntPtr.Zero, SND_FILENAME | SND_ASYNC);
                else PlaySoundW("SystemAsterisk", IntPtr.Zero, SND_ALIAS | SND_ASYNC);
                return;
            }

            // Linux: try the freedesktop "complete" sound with whichever player exists.
            foreach (var (exe, args) in new[]
            {
                ("canberra-gtk-play", "-i complete"),
                ("paplay", "/usr/share/sounds/freedesktop/stereo/complete.oga"),
                ("aplay", "/usr/share/sounds/alsa/Front_Center.wav"),
            })
            {
                try
                {
                    var p = Process.Start(new ProcessStartInfo(exe, args)
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    });
                    if (p != null) return;   // fire and forget
                }
                catch { /* try next */ }
            }
        }
        catch { /* sound is a nicety, never an error */ }
    }
}
