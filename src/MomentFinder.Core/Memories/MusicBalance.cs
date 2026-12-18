namespace MomentFinder.Memories;

/// <summary>
/// How loud the music is against the videos' own sound (voices, wind), one number for the show and for the videos
/// made: 0 only the videos' sound (the music gives way to them completely), 100 only the music (the videos are
/// silent), 50 both at full. In between one of them is turned down gradually.
/// </summary>
public static class MusicBalance
{
    /// <summary>The music in front, the voices still heard: memories are watched with their music.</summary>
    public const int Default = 75;
    /// <summary>The most that is turned down: silent enough (libVLC's own gain goes no lower).</summary>
    private const double QuietestDb = -20;

    /// <summary>The videos' own sound, in decibels (0: as it is).</summary>
    public static double VideoDb(int balance) =>
        balance <= 50 ? 0 : QuietestDb * (Math.Min(100, balance) - 50) / 50;

    /// <summary>The music while a video plays its sound, in decibels (0: as loud as alone).</summary>
    public static double MusicUnderDb(int balance) =>
        balance >= 50 ? 0 : QuietestDb * (50 - Math.Max(0, balance)) / 50;

    public static double Linear(double db) => Math.Pow(10, db / 20);
}
