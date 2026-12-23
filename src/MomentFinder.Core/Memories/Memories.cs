using MomentFinder.Library;

namespace MomentFinder.Memories;

public enum MemoriesShow
{
    PhotosAndVideos,
    Photos,
    Videos,
}

public enum MemoriesOrder
{
    OldestFirst,
    NewestFirst,
    Shuffle,
}

public enum MemoriesLength
{
    /// <summary>Every photo and every moment found.</summary>
    Everything,
    /// <summary>About PerYearMinutes of each year: the best of it, spread over the year.</summary>
    PerYear,
    /// <summary>About TotalMinutes altogether: the best, spread over the days.</summary>
    InTotal,
}

/// <summary>What the user asked to see: who, where, when, what of it and how much.</summary>
public sealed record MemoriesOptions
{
    /// <summary>The people it is about; nobody: everything in the place and the years.</summary>
    public IReadOnlyList<long> PersonIds { get; init; } = [];
    /// <summary>With several people: only where all of them are together (otherwise any of them).</summary>
    public bool Together { get; init; }
    public long? SourceId { get; init; }
    /// <summary>With SourceId: only this folder of the source and the folders in it.</summary>
    public string? Folder { get; init; }
    /// <summary>Several folders chosen together (any of them, each with the folders in it), e.g. two days of a trip.</summary>
    public IReadOnlyList<FolderRef> Folders { get; init; } = [];
    public int? FromYear { get; init; }
    /// <summary>The last year, the whole of it.</summary>
    public int? ToYear { get; init; }
    public MemoriesShow Show { get; init; }
    public MemoriesOrder Order { get; init; }
    public MemoriesLength Length { get; init; }
    public int PerYearMinutes { get; init; } = 3;
    public int TotalMinutes { get; init; } = 5;
    /// <summary>How long a photo stays.</summary>
    public int PhotoSeconds { get; init; } = 5;
    /// <summary>The longest a single moment of a video plays (its middle is taken when it is longer).</summary>
    public int MomentSeconds { get; init; } = 12;
    /// <summary>The shortest a scene of a video plays: a shorter moment gets some of the video around it.</summary>
    public int MinMomentSeconds { get; init; } = 6;
    /// <summary>
    /// In 360 videos the one holding the camera is in the picture all the time: the view follows the others first,
    /// and them where nobody else is to be seen, in about this part of the 360 scenes (percent; 0 never).
    /// </summary>
    public int HolderPart { get; init; } = 15;
    /// <summary>
    /// 360 videos that are not ready (only in the cloud, without a playing copy) are taken too: a video made of them
    /// downloads them first. Off: only those that are ready.
    /// </summary>
    public bool Prepare360 { get; init; }
}

public enum ShotKind
{
    Photo,
    Video,
}

/// <summary>
/// One thing shown: a photo for a few seconds (StartMs 0, EndMs how long it stays), or a part of a video.
/// Worth (0..1) says how much it is worth showing when not everything fits.
/// </summary>
public sealed record Shot(MediaItem Item, int StartMs, int EndMs, double Worth, ShotKind Kind)
{
    public int LengthMs => EndMs - StartMs;
    public bool IsVideo => Kind == ShotKind.Video;
    /// <summary>A 360 video: a view follows Track (a person's path in it; null: whoever of PersonIds is there).</summary>
    public bool Is360 => IsVideo && Media.Fisheye360.IsDualFisheye(Item.RelPath);
    public long? Track { get; init; }
    public IReadOnlyList<long> PersonIds { get; init; } = [];
    /// <summary>A view of the one holding the 360 camera: only so much of them (MemoriesOptions.HolderPart).</summary>
    public bool Holder { get; init; }
    /// <summary>A jump in a 360 video (its motion sensors): how long it flies; 0 otherwise.</summary>
    public int AirMs { get; init; }
}

/// <summary>
/// The shots in the order they play, how long they take together, and what was left out and why: 360 items, and
/// photos of a series of the same view that gave its best one.
/// </summary>
/// <param name="LeftOut360">360 photos (not in Memories yet).</param>
/// <param name="Unready360">360 videos not ready (only in the cloud) and not to be prepared.</param>
/// <param name="NotLooked360">360 videos here the people analysis has not looked at yet: nobody to follow in them yet.</param>
/// <param name="Nameless360">360 videos here with people, none of them named: they give only a view ahead.</param>
public sealed record MemoriesPlan(IReadOnlyList<Shot> Shots, long TotalMs, int LeftOut360, int LeftOutAlike = 0, int Unready360 = 0,
    int NotLooked360 = 0, int Nameless360 = 0)
{
    public static readonly MemoriesPlan Empty = new([], 0, 0);
}
