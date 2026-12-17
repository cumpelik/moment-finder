using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MomentFinder.App.Services;
using MomentFinder.Library;

namespace MomentFinder.App.ViewModels;

/// <summary>Where Show me in the guide takes the user.</summary>
public enum GuidePlace { AddFolder, Reading, People, FolderBackup, LibraryCloud, Search, Bucket, Upload, MoveDelete, CloudJobs, OtherComputer }

/// <summary>A step of getting started, or a task done later: what it is, and whether it is done.</summary>
public sealed record GuideItem(GuidePlace Place, string Title, string Text, bool Done = false, string Number = "")
{
    public bool NotDone => !Done;
    public bool HasNumber => Number.Length > 0 && !Done;
}

/// <summary>
/// The guide: getting started as steps in the order a new user goes (folders, reading them, people, the cloud), each
/// ticked by itself when the library shows it done, and the everyday tasks after that. Show me goes to the place.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>"Getting started 2/5" while steps are left, then "Help".</summary>
    [ObservableProperty] private string _guideButtonText = "Getting started";
    [ObservableProperty] private bool _guideStepsLeft = true;
    /// <summary>What to do at the place Show me went to: one line above the photos until it is closed.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasGuideText))] private string _guideText = "";
    public bool HasGuideText => GuideText.Length > 0;

    /// <summary>The AI models are on this computer (the search model is the first one).</summary>
    public bool AiInstalled => _host.SceneModelInstalled;

    [RelayCommand]
    private void CloseGuideText() => GuideText = "";

    partial void OnCanDownloadModelChanged(bool value) => UpdateGuideButton();

    private void UpdateGuideButton()
    {
        var steps = GuideSteps();
        var done = steps.Count(s => s.Done);
        GuideStepsLeft = done < steps.Count;
        GuideButtonText = GuideStepsLeft ? $"Getting started {done}/{steps.Count}" : "Help";
    }

    public IReadOnlyList<GuideItem> GuideSteps()
    {
        var sources = _sources;
        var stats = _counts?.Stats;
        var persons = _counts?.Persons ?? [];
        var groups = _counts?.Groups ?? 0;
        var mirrors = _host.Cloud.Mirrors();
        var inCloud = sources.Count(s => s.Kind == SourceKinds.Cloud) + mirrors.Select(m => m.SourceId).Distinct().Count();
        var library = _host.Cloud.BackupCloud;
        var aiInstalled = AiInstalled;
        var read = stats is { Total: > 0 } && stats.Analyzed >= stats.Total && aiInstalled;

        return
        [
            new(GuidePlace.AddFolder, "Add your folders",
                sources.Count > 0
                    ? $"{Format.Count(sources.Count, "folder", "folders")} in the library. More can be added any time, with the + at SOURCES."
                    : "The folders with your photos and videos: on this computer, on a disk, or in a cloud (OneDrive, Google Drive, S3 and more). Nothing in them is changed.",
                sources.Count > 0, "1"),
            new(GuidePlace.Reading, "Let MomentFinder look at them",
                !aiInstalled ? "First download the AI models, once: then everything runs on this computer. MomentFinder looks at every photo and video, and you can use it meanwhile."
                : stats is not { Total: > 0 } ? "When folders are added, it looks at every photo and video by itself."
                : read ? $"All {stats.Total:N0} photos and videos are looked at. New ones are looked at by themselves."
                : $"{stats.Analyzed:N0} of {stats.Total:N0} looked at so far. Search and naming people work meanwhile, and get better as it goes.",
                read, "2"),
            new(GuidePlace.People, "Name the people",
                persons.Count > 0
                    ? $"{Format.Count(persons.Count, "person has", "people have")} a name. Who is this? and Review suggestions show what is new."
                    : "Who is this? shows the faces nobody named yet" + (groups > 0 ? $" ({groups:N0} groups)" : "") +
                      ". Name a few, and MomentFinder finds them in the other photos; Review suggestions asks about those it is not sure of.",
                persons.Count > 0, "3"),
            new(GuidePlace.FolderBackup, "Keep the photos safe in a cloud",
                inCloud > 0
                    ? $"{Format.Count(inCloud, "folder is", "folders are")} backed up or in a cloud. The cloud beside a folder on the left says how it is."
                    : "The cloud beside a folder on the left: back it up to a cloud (OneDrive, Google Drive, S3 and more), or clone it there to free the disk.",
                inCloud > 0, "4"),
            new(GuidePlace.LibraryCloud, "Keep the library in a cloud too",
                library != null
                    ? $"The library is kept in {library.Name}. Settings has its recovery string, and the way to share it with the family."
                    : "The names, people, buckets and folders: with one recovery string they come back on a new computer, and the family can share one library.",
                library != null, "5"),
        ];
    }

    public IReadOnlyList<GuideItem> GuideTasks() =>
    [
        new(GuidePlace.Search, "Find photos and videos", "Type what is in the picture, a name or a year: skier, Anna beach 2023, video birthday."),
        new(GuidePlace.Bucket, "Pick photos for a photo book", "A bucket collects them in your order, and copies them out to a folder, numbered."),
        new(GuidePlace.Upload, "Put photos into a folder in the cloud",
            "From this computer, or from another storage like OneDrive: dragged onto the folder where they belong."),
        new(GuidePlace.MoveDelete, "Move or delete in a folder in the cloud", "Photos, videos or whole folders."),
        new(GuidePlace.CloudJobs, "See or stop an upload", "Every upload, copy, move and delete in the cloud: how far it is, and what did not go."),
        new(GuidePlace.OtherComputer, "Your library on another computer", "With the recovery string: the same names, people and buckets there."),
    ];

    /// <summary>A folder in the cloud that photos can be put into, for Show me of uploading, moving and deleting.</summary>
    public SidebarEntry? FirstCloudFolder => SidebarItems.OfType<SidebarEntry>().FirstOrDefault(e => e.Kind == SidebarKind.Source && e.CanUpload);

    /// <summary>A folder on this computer with no cloud yet, for Show me of the backup.</summary>
    public SidebarEntry? FolderWithoutCloud => SidebarItems.OfType<SidebarEntry>()
        .FirstOrDefault(e => e.Kind == SidebarKind.Source && e.CloudIdle && !e.IsAway) ??
        SidebarItems.OfType<SidebarEntry>().FirstOrDefault(e => e.Kind == SidebarKind.Source && e.HasCloudButton);

    public SidebarEntry? PeopleEntry => SidebarItems.OfType<SidebarEntry>().FirstOrDefault(e => e.Kind == SidebarKind.Groups);

    /// <summary>What to do there, said after Show me went to the place.</summary>
    public static string GuideHint(GuidePlace place, bool aiInstalled, bool hasCloudFolder) => place switch
    {
        GuidePlace.AddFolder => "Click + at SOURCES: Folder... is a folder on this computer or a disk, Folder in the cloud... one in OneDrive, Google Drive, S3 and more.",
        GuidePlace.Reading when !aiInstalled => "Click Download AI models above. The rest goes by itself: the line at the bottom says how far it is.",
        GuidePlace.Reading => "The line at the bottom says what is being looked at and how far. The pause button left of it stops all the work for a while.",
        GuidePlace.People => "Click a face and type who it is. A stranger gets the crossed eye. Then Review suggestions on the left asks about the photos MomentFinder is not sure of.",
        GuidePlace.FolderBackup => "Click the cloud beside a folder on the left: back it up to a cloud, or clone it there.",
        GuidePlace.Search => "Type into the search box: what is in the picture, a name, a year. The photos show as you type.",
        GuidePlace.Bucket => "Click + at BUCKETS and give it a name. Then select photos and press B (or Add to bucket above). Open the bucket on the left to order them and copy them out.",
        GuidePlace.Upload or GuidePlace.MoveDelete when !hasCloudFolder =>
            "This works in a folder in the cloud. Add one first: + at SOURCES, Folder in the cloud...",
        GuidePlace.Upload => "On the right: this computer's files, or Another storage... for OneDrive and the others. Drag them onto a folder on the left (the arrow opens the folders in it); it asks before it copies.",
        GuidePlace.MoveDelete => "Select photos, then Move or Delete on the ribbon above them. A whole folder: open the arrow at the folder on the left, choose the folder, then Move folder, Rename folder or Delete folder on the Cloud folder tab.",
        _ => "",
    };
}
