using CommunityToolkit.Mvvm.ComponentModel;
using Material.Icons;

namespace MomentFinder.App.ViewModels;

public enum SidebarKind
{
    All,
    /// <summary>Videos with moments worth watching: somebody named, big, for a few seconds.</summary>
    Best,
    /// <summary>Memories: the photos and video moments of chosen people, a place and years, played one after another.</summary>
    Memories,
    Source,
    /// <summary>A folder being cloned to the cloud: there already, its files on their way (the id is the folder's source).</summary>
    Clone,
    Bucket,
    Person,
    Groups,
    Review,
    /// <summary>What is going on: the work in the background as a page of its own.</summary>
    Activity,
}

/// <summary>A section title of the sidebar with its add button.</summary>
public sealed record SidebarHeader(string Title, string AddToolTip, SidebarKind Section)
{
    public bool CanAdd => AddToolTip.Length > 0;
}

/// <summary>How far a clone is: changes while the sidebar stays as it is.</summary>
public sealed partial class CloneProgress : ObservableObject
{
    [ObservableProperty] private string _text = "";
}

/// <summary>A selectable scope of the grid: the whole library, one source (or a folder in it) or one bucket.</summary>
public sealed record SidebarEntry(SidebarKind Kind, long Id, string Name, string Count, string ToolTip)
{
    // ---- a source's folders, opened under it like in a file manager ----
    /// <summary>A folder inside the source ("2019/Lyze", no slash at the ends); empty: the source itself.</summary>
    public string Folder { get; init; } = "";
    public bool IsSubfolder => Folder.Length > 0;
    /// <summary>A source or a folder in it: it has the place of the arrow, so the folders line up under each other.</summary>
    public bool IsFolderRow => Kind == SidebarKind.Source;
    /// <summary>How deep under its source: the row is moved right by it.</summary>
    public int Depth { get; init; }
    public Avalonia.Thickness Indent => new(Depth * 16, 0, 0, 0);
    /// <summary>It has folders in it: the arrow before it opens or closes them.</summary>
    public bool HasFolders { get; init; }
    public bool IsOpen { get; init; }
    /// <summary>The same place (the counts and states may differ): a source with the same folder, a bucket of the same id.</summary>
    public bool SamePlace(SidebarEntry? other) => other != null && other.Kind == Kind && other.Id == Id && other.Folder == Folder;

    // ---- what the analysis still has to do in a folder (with its folders) ----
    /// <summary>Photos and videos in it not gone through yet (people, the search, or only known from the cloud's list).</summary>
    public long Left { get; init; }
    public bool HasLeft => Left > 0;
    /// <summary>All that waits is only known from the cloud's list: a cloud instead of the clock.</summary>
    public bool LeftInCloud { get; init; }
    public MaterialIconKind LeftIcon => LeftInCloud ? MaterialIconKind.CloudDownloadOutline : MaterialIconKind.ProgressClock;
    /// <summary>What waits; none on a folder with nothing left, so the count there shows the row's own tip.</summary>
    public string? LeftTip { get; init; }

    /// <summary>A source in a cloud shows a cloud instead of a folder.</summary>
    public MaterialIconKind? IconOverride { get; init; }

    // ---- prepared for watching (Library.PreparedFolders) ----
    /// <summary>A source in the cloud or a folder in it: it can be prepared for watching.</summary>
    public bool IsCloud { get; init; }
    public bool CanPrepare => Kind == SidebarKind.Source && IsCloud && !IsPrepared;
    /// <summary>0 not prepared; 1 being prepared; 2 everything in it is here.</summary>
    public int PrepareState { get; init; }
    public bool IsPrepared => PrepareState > 0;
    public MaterialIconKind PrepareIcon => PrepareState == 2 ? MaterialIconKind.Popcorn : MaterialIconKind.ProgressDownload;
    public string PrepareTip { get; init; } = "";

    public MaterialIconKind Icon => IconOverride ?? Kind switch
    {
        SidebarKind.All => MaterialIconKind.ImageMultiple,
        SidebarKind.Best => MaterialIconKind.StarOutline,
        SidebarKind.Memories => MaterialIconKind.MovieOpenPlayOutline,
        SidebarKind.Source when IsSubfolder => MaterialIconKind.FolderOutline,
        SidebarKind.Source => MaterialIconKind.Folder,
        SidebarKind.Clone => MaterialIconKind.CloudUploadOutline,
        SidebarKind.Person => MaterialIconKind.AccountOutline,
        SidebarKind.Groups => MaterialIconKind.AccountQuestionOutline,
        SidebarKind.Review => MaterialIconKind.AccountCheckOutline,
        SidebarKind.Activity => MaterialIconKind.FormatListBulleted,
        _ => MaterialIconKind.BasketOutline,
    };

    /// <summary>Who is this and the review: work waiting for the user, not a person; they stand out from the names.</summary>
    public bool IsTask => Kind is SidebarKind.Groups or SidebarKind.Review;
    /// <summary>A task with something to do: its count is a badge instead of the quiet number.</summary>
    public bool HasBadge => IsTask && Count.Length > 0 && Count != "0";
    public bool HasPlainCount => HasCount && !HasBadge && !Counting;
    /// <summary>Its count (and for a source its folders) is still being read: a bar runs in the count's place.</summary>
    public bool Counting { get; init; }

    /// <summary>A local folder that is not on this computer now (a disk not connected, a library from another computer).</summary>
    public bool IsAway { get; init; }

    /// <summary>The button of a source that opens its window about the cloud, showing the state of its backup.</summary>
    public bool HasCloudButton => Kind is SidebarKind.Source or SidebarKind.Clone && !IsSubfolder;
    /// <summary>A copy on its way (a clone, a folder being added here): shown instead of the count.</summary>
    public CloneProgress? Progress { get; init; }
    public bool HasProgress => Progress != null;
    public bool HasCount => Progress == null;
    public MaterialIconKind CloudIcon { get; init; } = MaterialIconKind.CloudArrowUpOutline;
    public string CloudTip { get; init; } = "";
    /// <summary>The backup waits for the user (deleted files, a failure, stopped).</summary>
    public bool CloudAttention { get; init; }
    /// <summary>Backed up and all is well.</summary>
    public bool CloudDone { get; init; }
    /// <summary>Not connected: the button is there, quietly.</summary>
    public bool CloudIdle { get; init; }

    /// <summary>A folder that lives in the cloud and can be changed from here: files can be put into it.</summary>
    public bool CanUpload { get; init; }
    public bool CanRename => Kind is SidebarKind.Bucket or SidebarKind.Person;
    /// <summary>A folder in the cloud (not the source itself): it can be moved, renamed or deleted.</summary>
    public bool CanChangeFolder => CanUpload && IsSubfolder;
    public bool CanRescan => Kind == SidebarKind.Source && !IsSubfolder;
    public bool CanRemove => Kind is SidebarKind.Bucket or SidebarKind.Person || Kind == SidebarKind.Source && !IsSubfolder && !IsLocked;

    // ---- read-only (ReadOnlyLock) ----
    /// <summary>Read-only now: nothing in it changes from MomentFinder.</summary>
    public bool IsLocked { get; init; }
    /// <summary>Read-only, but turned off with the password until it is turned on again or the app ends.</summary>
    public bool IsTurnedOff { get; init; }
    public bool CanMakeReadOnly => Kind == SidebarKind.Source && !IsSubfolder && !IsLocked && !IsTurnedOff;
    /// <summary>A person or a folder: its memories can be played (the page Memories opens for it).</summary>
    public bool CanMemories => Kind is SidebarKind.Person or SidebarKind.Source;
    public string MemoriesText => Kind == SidebarKind.Person ? $"Memories of {Name}" : "Memories of this folder";
    public bool HasMenu => CanRename || CanRescan || CanRemove || HasCloudButton || CanUpload || CanMemories || CanPrepare || IsPrepared;
    public string RemoveText => Kind switch
    {
        SidebarKind.Source => "Remove from the library (files stay)",
        SidebarKind.Person => "Forget this person (photos stay)",
        _ => "Delete bucket (photos stay)",
    };
}
