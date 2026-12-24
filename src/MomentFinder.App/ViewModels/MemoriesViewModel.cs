using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MomentFinder.App.Services;
using MomentFinder.Library;
using MomentFinder.Memories;

namespace MomentFinder.App.ViewModels;

/// <summary>Somebody the memories are about, or somebody who can be added.</summary>
public sealed record MemoriesPerson(long Id, string Name, long MediaCount)
{
    public string AddText => $"{Name}  ({MediaCount:N0})";
    public override string ToString() => Name;
}

/// <summary>Where the memories are taken from: the whole library, a source, a folder in it, or several folders.</summary>
public sealed record MemoriesPlace(string Name, long? SourceId, string Folder)
{
    /// <summary>Several folders chosen together on the left (with Ctrl or Shift): any of them.</summary>
    public IReadOnlyList<FolderRef> Folders { get; init; } = [];
    public bool IsSeveral => Folders.Count > 1;
    public bool IsSame(IReadOnlyList<FolderRef> folders) => Folders.Count == folders.Count && Folders.All(folders.Contains);
    public override string ToString() => Name;
}

/// <summary>One shot of the proposal: its picture, when it is from and how long it plays.</summary>
public sealed class ShotTile(Shot shot)
{
    public Shot Shot { get; } = shot;
    /// <summary>
    /// A video on this computer shows the picture of its moment. One in the cloud shows its usual thumbnail: the
    /// moment's picture would be read from the cloud for every tile, over the line the show needs.
    /// </summary>
    public TileViewModel Tile { get; } = new(shot.Item, shot.IsVideo && shot.Item.Remote == null ? shot.StartMs + Math.Min(1000, shot.LengthMs / 2) : 0);
    public bool IsVideo => Shot.IsVideo;
    /// <summary>A view of a 360 video that follows somebody: made when it is played or a video is made of it.</summary>
    public bool Is360 => Shot.Is360;
    /// <summary>A jump the camera's motion sensors felt.</summary>
    public bool IsJump => Shot.AirMs > 0;
    public string JumpText => $"A jump: {Shot.AirMs / 1000.0:0.0} s in the air";
    public string When => Shot.Item.Taken.ToString("d. M. yyyy");
    /// <summary>How long it plays; a video also says how long it is, so a cut of a long video does not look like all of it.</summary>
    public string Length => Shot.IsVideo && Shot.Item.DurationMs is { } whole && whole > Shot.LengthMs + 500
        ? $"{Format.Duration(Shot.LengthMs)} of {Format.Duration(whole)}"
        : Format.Duration(Shot.LengthMs);
    public string ToolTip => Shot.IsVideo
        ? $"{Shot.Item.FileName}\n{Shot.Item.Taken:d. M. yyyy H:mm}\nPlays {Format.Duration(Shot.StartMs)} to {Format.Duration(Shot.EndMs)}" +
          (Shot.Item.DurationMs is { } ms ? $" of the {Format.Duration(ms)} video" : " of the video")
        : $"{Shot.Item.FileName}\n{Shot.Item.Taken:d. M. yyyy H:mm}\nShown for {Format.Duration(Shot.LengthMs)}";
}

/// <summary>
/// The page Memories: who, where, when and how much, and right under it what that gives, in the order it plays.
/// Every change of a choice builds the proposal again; Play plays exactly what is shown.
/// </summary>
public sealed partial class MemoriesViewModel : ObservableObject
{
    private readonly LibraryHost _host;
    private readonly DispatcherTimer _debounce;
    private readonly HashSet<(long MediaId, int StartMs)> _removed = [];
    private int _version;
    private int _seed = Environment.TickCount;
    /// <summary>Choices are being set from the saved ones or for another place: one build at the end, nothing saved meanwhile.</summary>
    private bool _setting;

    public ThumbnailLoader Thumbnails { get; }

    /// <summary>The shots to play, as shown.</summary>
    public event Action<IReadOnlyList<Shot>>? PlayRequested;

    public MemoriesViewModel(LibraryHost host, ThumbnailLoader thumbnails, MovieJobsViewModel movies)
    {
        _host = host;
        Thumbnails = thumbnails;
        Movies = movies;
        _musicFolder = host.Db.GetSetting("music_folder") ?? "";
        _musicOff = host.Db.GetSetting("music_off") == "1";
        _playMusic = host.Db.GetSetting("memories_music") != "0";
        _musicBalance = int.TryParse(host.Db.GetSetting("music_balance"), out var balance) ? Math.Clamp(balance, 0, 100) : Memories.MusicBalance.Default;
        _moviesFolder = host.Db.GetSetting("movies_folder") is { Length: > 0 } chosen ? chosen : DefaultMoviesFolder();
        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) =>
        {
            _debounce!.Stop();
            _ = BuildAsync();
        });
        _debounce.Stop();
        Places.Add(new MemoriesPlace("The whole library", null, ""));
        _place = Places[0];
        Load();
    }

    // ---- who ----

    public ObservableCollection<MemoriesPerson> Who { get; } = [];
    /// <summary>The named people not chosen yet.</summary>
    [ObservableProperty] private List<MemoriesPerson> _canAdd = [];
    [ObservableProperty] private bool _together;
    public bool Any { get => !Together; set { if (value) Together = false; } }
    public bool HasSeveral => Who.Count > 1;
    public bool HasNobody => Who.Count == 0;
    public bool HasPeopleToAdd => CanAdd.Count > 0;
    /// <summary>Nobody has a name yet: said instead of an empty list.</summary>
    [ObservableProperty] private bool _nobodyNamed;

    /// <summary>Somebody picked in the list of people to add.</summary>
    public void AddPerson(MemoriesPerson person)
    {
        if (Who.All(p => p.Id != person.Id)) Who.Add(person);
        WhoChanged();
    }

    [RelayCommand]
    private void RemovePerson(MemoriesPerson person)
    {
        Who.Remove(person);
        WhoChanged();
    }

    private void WhoChanged()
    {
        OnPropertyChanged(nameof(HasSeveral));
        OnPropertyChanged(nameof(HasNobody));
        RefreshPeople();
        SuggestTitle();
        Changed();
    }

    partial void OnTogetherChanged(bool value)
    {
        OnPropertyChanged(nameof(Any));
        Changed();
    }

    /// <summary>The names as they are now (renamed, new, forgotten people).</summary>
    private void RefreshPeople()
    {
        var all = _host.People.ListPersons().Select(p => new MemoriesPerson(p.Id, p.Name, p.MediaCount)).ToList();
        for (var i = Who.Count - 1; i >= 0; i--)
        {
            if (all.FirstOrDefault(p => p.Id == Who[i].Id) is { } now)
            {
                if (now != Who[i]) Who[i] = now;
            }
            else Who.RemoveAt(i);
        }
        // Those with the most photos first: they are the ones asked for most.
        CanAdd = all.Where(p => Who.All(w => w.Id != p.Id)).OrderByDescending(p => p.MediaCount).ThenBy(p => p.Name).ToList();
        NobodyNamed = all.Count == 0;
        OnPropertyChanged(nameof(HasPeopleToAdd));
        OnPropertyChanged(nameof(HasSeveral));
        OnPropertyChanged(nameof(HasNobody));
    }

    // ---- where and when ----

    public ObservableCollection<MemoriesPlace> Places { get; } = [];
    [ObservableProperty] private MemoriesPlace _place;

    partial void OnPlaceChanged(MemoriesPlace value)
    {
        // The list being rebuilt pushes null in: the place stays.
        if (value == null) return;
        SuggestTitle();
        Changed();
    }

    private void RefreshPlaces()
    {
        var chosen = Place;
        _setting = true;
        Places.Clear();
        Places.Add(new MemoriesPlace("The whole library", null, ""));
        foreach (var s in _host.Repo.ListSources().Where(s => s.Enabled))
            Places.Add(new MemoriesPlace(s.Name, s.Id, ""));
        Place = chosen.IsSeveral ? PlaceOf(chosen.Folders) : PlaceOf(chosen.SourceId, chosen.Folder);
        _setting = false;
    }

    /// <summary>The place in the list; a folder inside a source is added under it.</summary>
    private MemoriesPlace PlaceOf(long? sourceId, string folder)
    {
        if (Places.FirstOrDefault(p => p.SourceId == sourceId && p.Folder == folder) is { } known) return known;
        if (Places.FirstOrDefault(p => p.SourceId == sourceId && p.Folder == "") is not { SourceId: not null } source) return Places[0];
        var place = new MemoriesPlace($"{source.Name} / {folder}", sourceId, folder);
        Places.Insert(Places.IndexOf(source) + 1, place);
        return place;
    }

    /// <summary>Several folders as one place in the list: "Photos / 2026-04-Gastein / 03, 04" when they are side by side.</summary>
    private MemoriesPlace PlaceOf(IReadOnlyList<FolderRef> folders)
    {
        if (folders.Count == 1) return PlaceOf(folders[0].SourceId, folders[0].Folder);
        if (Places.FirstOrDefault(p => p.IsSame(folders)) is { } known) return known;
        var sources = Places.Where(p => p.SourceId != null && p.Folder.Length == 0 && !p.IsSeveral).ToDictionary(p => p.SourceId!.Value);
        // Without their source in the list (removed, turned off): the whole library.
        if (folders.Count == 0 || folders.Any(f => !sources.ContainsKey(f.SourceId))) return Places[0];
        var parent = Parent(folders[0].Folder);
        var name = folders.All(f => f.SourceId == folders[0].SourceId && f.Folder.Length > 0 && Parent(f.Folder) == parent)
            ? string.Join(" / ", new[] { sources[folders[0].SourceId].Name, parent.Replace("/", " / ") }.Where(n => n.Length > 0)) + " / " +
              string.Join(", ", folders.Select(f => f.Folder.Split('/')[^1]))
            : string.Join(" + ", folders.Select(f => f.Folder.Length > 0 ? $"{sources[f.SourceId].Name} / {f.Folder.Replace("/", " / ")}" : sources[f.SourceId].Name));
        var place = new MemoriesPlace(name, null, "") { Folders = folders };
        Places.Insert(Places.IndexOf(sources[folders[0].SourceId]) + 1, place);
        return place;
    }

    private static string Parent(string folder) => folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : "";

    [ObservableProperty] private int _minYear = 1990;
    [ObservableProperty] private int _maxYear = DateTime.Now.Year;
    [ObservableProperty] private int _fromYear;
    [ObservableProperty] private int _toYear;

    partial void OnFromYearChanged(int value)
    {
        if (ToYear < value && !_setting) ToYear = value;
        Changed();
    }

    partial void OnToYearChanged(int value)
    {
        if (FromYear > value && !_setting) FromYear = value;
        Changed();
    }

    // ---- what, in which order, how much ----

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowBoth), nameof(ShowPhotos), nameof(ShowVideos), nameof(HasPhotos), nameof(HasVideos))]
    private MemoriesShow _show;
    public bool ShowBoth { get => Show == MemoriesShow.PhotosAndVideos; set { if (value) Show = MemoriesShow.PhotosAndVideos; } }
    public bool ShowPhotos { get => Show == MemoriesShow.Photos; set { if (value) Show = MemoriesShow.Photos; } }
    public bool ShowVideos { get => Show == MemoriesShow.Videos; set { if (value) Show = MemoriesShow.Videos; } }
    public bool HasPhotos => Show != MemoriesShow.Videos;
    public bool HasVideos => Show != MemoriesShow.Photos;
    partial void OnShowChanged(MemoriesShow value) => Changed();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(OldestFirst), nameof(NewestFirst), nameof(Shuffled))]
    private MemoriesOrder _order;
    public bool OldestFirst { get => Order == MemoriesOrder.OldestFirst; set { if (value) Order = MemoriesOrder.OldestFirst; } }
    public bool NewestFirst { get => Order == MemoriesOrder.NewestFirst; set { if (value) Order = MemoriesOrder.NewestFirst; } }
    public bool Shuffled { get => Order == MemoriesOrder.Shuffle; set { if (value) Order = MemoriesOrder.Shuffle; } }

    partial void OnOrderChanged(MemoriesOrder value)
    {
        // Shuffled anew each time it is chosen.
        if (value == MemoriesOrder.Shuffle) _seed = Environment.TickCount;
        Changed();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Everything), nameof(PerYear), nameof(InTotal))]
    private MemoriesLength _length;
    public bool Everything { get => Length == MemoriesLength.Everything; set { if (value) Length = MemoriesLength.Everything; } }
    public bool PerYear { get => Length == MemoriesLength.PerYear; set { if (value) Length = MemoriesLength.PerYear; } }
    public bool InTotal { get => Length == MemoriesLength.InTotal; set { if (value) Length = MemoriesLength.InTotal; } }
    partial void OnLengthChanged(MemoriesLength value) => Changed();

    [ObservableProperty] private int _perYearMinutes = 3;
    [ObservableProperty] private int _totalMinutes = 5;
    [ObservableProperty] private int _photoSeconds = 5;
    [ObservableProperty] private int _momentSeconds = 12;

    partial void OnPerYearMinutesChanged(int value)
    {
        // Setting the number means that length is wanted.
        if (!_setting) Length = MemoriesLength.PerYear;
        Changed();
    }

    partial void OnTotalMinutesChanged(int value)
    {
        if (!_setting) Length = MemoriesLength.InTotal;
        Changed();
    }

    partial void OnPhotoSecondsChanged(int value) => Changed();
    /// <summary>The shortest a scene of a video plays (MemoriesOptions.MinMomentSeconds).</summary>
    [ObservableProperty] private int _minMomentSeconds = 6;

    partial void OnMomentSecondsChanged(int value)
    {
        // From never more than to: the other end follows.
        if (!_setting && MinMomentSeconds > value) MinMomentSeconds = value;
        Changed();
    }

    /// <summary>In 360 videos how many of the scenes are of the one holding the camera (MemoriesOptions.HolderPart), the slider.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HolderPartText))] private int _holderPart = 15;

    partial void OnHolderPartChanged(int value) => Changed();

    /// <summary>What the slider is set to, in words beside it.</summary>
    public string HolderPartText => HolderPart <= 0 ? "never" : $"in about {HolderPart} % of the scenes";

    partial void OnMinMomentSecondsChanged(int value)
    {
        if (!_setting && MomentSeconds < value) MomentSeconds = value;
        Changed();
    }

    // ---- the proposal ----

    [ObservableProperty] private ObservableCollection<ShotTile> _shots = [];
    [ObservableProperty] private string _summary = "";
    /// <summary>What was left out or cannot be shown yet, and why.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNotes))] private string _notesText = "";
    public bool HasNotes => NotesText.Length > 0;
    /// <summary>Why there is nothing to play (empty: there is something).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))] private string _emptyText = "";
    public bool IsEmpty => EmptyText.Length > 0;
    [ObservableProperty] private bool _hasShots;
    [ObservableProperty] private bool _working;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRemoved))] private string _removedText = "";
    public bool HasRemoved => RemovedText.Length > 0;

    private MemoriesOptions Options() => new()
    {
        PersonIds = Who.Select(p => p.Id).ToList(),
        Together = Together && Who.Count > 1,
        SourceId = Place.IsSeveral ? null : Place.SourceId,
        Folder = !Place.IsSeveral && Place.Folder.Length > 0 ? Place.Folder : null,
        Folders = Place.IsSeveral ? Place.Folders : [],
        FromYear = FromYear > MinYear ? FromYear : null,
        ToYear = ToYear < MaxYear ? ToYear : null,
        Show = Show,
        Order = Order,
        Length = Length,
        PerYearMinutes = Math.Max(1, PerYearMinutes),
        TotalMinutes = Math.Max(1, TotalMinutes),
        PhotoSeconds = Math.Max(1, PhotoSeconds),
        MomentSeconds = Math.Max(3, MomentSeconds),
        MinMomentSeconds = Math.Clamp(MinMomentSeconds, 1, Math.Max(3, MomentSeconds)),
        Prepare360 = Prepare360,
        HolderPart = Math.Clamp(HolderPart, 0, 100),
    };

    /// <summary>A choice changed: remembered, and the proposal follows in a moment.</summary>
    private void Changed()
    {
        if (_setting) return;
        _host.Db.SetSettingSoon("memories_options", JsonSerializer.Serialize(Options()));
        _debounce.Stop();
        _debounce.Start();
    }

    private async Task BuildAsync()
    {
        var version = ++_version;
        var options = Options();
        var seed = _seed;
        Working = true;
        MemoriesPlan plan;
        try
        {
            plan = await Task.Run(() => new MemoriesBuilder(_host.Repo, _host.People, _host.SceneIndex).Build(options, seed));
        }
        catch (Exception e) when (e is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            // The library is busy or being replaced: asked again at the next change.
            plan = MemoriesPlan.Empty;
        }
        if (version != _version) return;
        Working = false;
        _leftOut360 = plan.LeftOut360;
        _unready360 = plan.Unready360;
        _notLooked360 = plan.NotLooked360;
        _nameless360 = plan.Nameless360;
        _leftOutAlike = plan.LeftOutAlike;
        Shots = new ObservableCollection<ShotTile>(plan.Shots.Where(s => !_removed.Contains((s.Item.Id, s.StartMs))).Select(s => new ShotTile(s)));
        Summarize();
    }

    private int _leftOut360;
    private int _unready360;
    private int _notLooked360;
    private int _nameless360;
    private int _leftOutAlike;

    /// <summary>What the shots shown come to, or why there are none.</summary>
    private void Summarize()
    {
        var shots = Shots.Select(t => t.Shot).ToList();
        HasShots = shots.Count > 0;
        RemovedText = _removed.Count == 0 ? "" : $"Put back the {Format.Count(_removed.Count, "one", "ones")} taken out";
        var photos = shots.Count(s => !s.IsVideo);
        var moments = shots.Count - photos;
        var parts = new List<string>();
        if (photos > 0) parts.Add(Format.Count(photos, "photo", "photos"));
        if (moments > 0) parts.Add(Format.Count(moments, "video moment", "video moments"));
        var notes = new List<string>();
        if (_leftOutAlike > 0) notes.Add($"of photos of the same view the best one: {Format.Count(_leftOutAlike, "look-alike", "look-alikes")} left out");
        if (_leftOut360 > 0) notes.Add($"{Format.Count(_leftOut360, "360 photo", "360 photos")} left out");
        if (_unready360 > 0) notes.Add($"{Format.Count(_unready360, "360 video is", "360 videos are")} not ready, only in the cloud");
        if (_notLooked360 > 0)
            notes.Add($"in {Format.Count(_notLooked360, "360 video", "360 videos")} the people are not looked for yet (What is going on says how far): " +
                      (Who.Count == 0 ? "a view ahead until then" : "nobody to follow in them yet"));
        if (_nameless360 > 0) notes.Add($"in {Format.Count(_nameless360, "360 video", "360 videos")} nobody has a name yet: whoever is there for a while is followed (named in Who is this?, they can be chosen)");
        var views = shots.Count(s => s.Is360 && _host.Views360.Ready(s.Item, MovieShot.Of(s)) == null);
        if (views > 0) notes.Add($"{Format.Count(views, "view of a 360 video is", "views of 360 videos are")} made when you play or make a video (a minute or so each, kept then)");
        Summary = shots.Count == 0 ? "" : $"{string.Join(" and ", parts)}, {Format.Span(TimeSpan.FromMilliseconds(shots.Sum(s => (long)s.LengthMs)))}";
        // Why something may be missing: under the summary, also when there is nothing.
        NotesText = notes.Count == 0 ? "" : string.Concat(notes.Select(n => char.ToUpperInvariant(n[0]) + n[1..] + ". "));
        EmptyText = shots.Count > 0 ? ""
            : _removed.Count > 0 ? "Everything was taken out."
            : NobodyNamed && Who.Count == 0 && _host.Repo.Years() == null ? "The library is empty: add a folder with photos and videos first."
            : Who.Count > 0 ? $"Nothing of {string.Join(Together && Who.Count > 1 ? " with " : " or ", Who.Select(p => p.Name))} in this place and these years."
            : "Nothing in this place and these years.";
    }

    [RelayCommand]
    private void Remove(ShotTile tile)
    {
        // Taken out of what is shown (nothing else comes in its place: the list does not jump).
        _removed.Add((tile.Shot.Item.Id, tile.Shot.StartMs));
        Shots.Remove(tile);
        Summarize();
    }

    [RelayCommand]
    private void PutBack()
    {
        _removed.Clear();
        _ = BuildAsync();
    }

    /// <summary>What the show could not play (it did not come from the cloud in time, or does not open): said, not hidden.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLeftOut))] private string _leftOutText = "";
    public bool HasLeftOut => LeftOutText.Length > 0;

    /// <summary>The show ended: what it left out.</summary>
    public void Played(IReadOnlyList<Shot> leftOut)
    {
        LeftOutText = leftOut.Count == 0 ? ""
            : $"{Format.Count(leftOut.Count, "shot was", "shots were")} left out (not here from the cloud in time, or the file does not open): " +
              string.Join(", ", leftOut.Select(s => s.Item.FileName).Distinct().Take(5)) + (leftOut.Select(s => s.Item.Id).Distinct().Count() > 5 ? ", ..." : "");
    }

    [RelayCommand]
    private void Play()
    {
        var shots = Shots.Select(t => t.Shot).ToList();
        LeftOutText = "";
        if (shots.Count > 0) PlayRequested?.Invoke(shots);
    }

    // ---- 360 videos ----

    /// <summary>
    /// 360 videos that are not ready (only in the cloud, no playing copy on this computer) are taken too: a video
    /// made of them downloads them first (gigabytes, slow). Off: only the ready ones.
    /// </summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReadyOnly360))] private bool _prepare360;
    public bool ReadyOnly360 { get => !Prepare360; set { if (value) Prepare360 = false; } }
    partial void OnPrepare360Changed(bool value) => Changed();

    // ---- making a video of it ----

    /// <summary>The movies being made and made: their cards show under the choices.</summary>
    public MovieJobsViewModel Movies { get; }

    /// <summary>What the movie opens with; empty: it starts with its first shot.</summary>
    [ObservableProperty] private string _movieTitle = "";
    /// <summary>The title was typed: it stays when the people or the place change.</summary>
    private bool _titleByHand;
    private bool _suggesting;

    partial void OnMovieTitleChanged(string value)
    {
        if (!_suggesting) _titleByHand = value.Trim().Length > 0;
    }

    /// <summary>The title follows what was chosen (the folder of a trip, the people) until one is typed.</summary>
    private void SuggestTitle()
    {
        if (_titleByHand || _setting && !_opening) return;
        _suggesting = true;
        MovieTitle = Place is { IsSeveral: true } several ? TitleOf(several.Folders)
            : Place is { Folder.Length: > 0 } folder ? folder.Folder.Split('/')[^1]
            : Who.Count > 0 ? Names(Who.Select(p => p.Name).ToList())
            : Place is { SourceId: not null } source ? source.Name
            : "";
        _suggesting = false;
    }

    /// <summary>Folders side by side: the one they are in (the trip of the days); otherwise their names.</summary>
    private static string TitleOf(IReadOnlyList<FolderRef> folders)
    {
        var parent = Parent(folders[0].Folder);
        return parent.Length > 0 && folders.All(f => f.SourceId == folders[0].SourceId && Parent(f.Folder) == parent)
            ? parent.Split('/')[^1]
            : Names(folders.Select(f => f.Folder.Split('/')[^1]).Where(n => n.Length > 0).ToList());
    }

    private static string Names(List<string> names) =>
        names.Count <= 1 ? string.Concat(names) : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    /// <summary>A folder with music; pieces of it play under the show and under a video. Chosen once, used every time.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMusic), nameof(HasMusicFolder), nameof(CanTurnMusicOn), nameof(MusicText))] private string _musicFolder;

    /// <summary>Turned off: the folder stays chosen, so turning it on again needs no new choice.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMusic), nameof(CanTurnMusicOn), nameof(MusicText))] private bool _musicOff;

    public bool HasMusicFolder => MusicFolder.Length > 0;
    public bool HasMusic => HasMusicFolder && !MusicOff;
    public bool CanTurnMusicOn => HasMusicFolder && MusicOff;
    public string MusicText => !HasMusicFolder ? "Off: only the videos' own sound"
        : MusicOff ? $"Off, the folder stays: {MusicFolder}"
        : MovieRenderer.MusicIn(MusicFolder) is { Count: > 0 } pieces ? $"On, from {MusicFolder}  ({Format.Count(pieces.Count, "piece", "pieces")})"
        : $"On, but {MusicFolder} has no music in it (mp3, m4a, flac, ogg, wav)";

    partial void OnMusicFolderChanged(string value) => _host.Db.SetSettingSoon("music_folder", value);

    /// <summary>A folder chosen, even the same one again: the music is on.</summary>
    public void ChooseMusic(string folder)
    {
        MusicFolder = folder;
        MusicOff = false;
    }

    partial void OnMusicOffChanged(bool value) => _host.Db.SetSettingSoon("music_off", value ? "1" : "0");

    [RelayCommand]
    private void NoMusic() => MusicOff = true;

    [RelayCommand]
    private void TurnMusicOn() => MusicOff = false;

    /// <summary>The music plays under the show here too, not only in the videos made (the show's bar has the same switch).</summary>
    [ObservableProperty] private bool _playMusic;

    partial void OnPlayMusicChanged(bool value) => _host.Db.SetSettingSoon("memories_music", value ? "1" : "0");

    /// <summary>Music against the videos' own sound (MusicBalance): for the show and for the videos made.</summary>
    [ObservableProperty] private int _musicBalance;

    partial void OnMusicBalanceChanged(int value) => _host.Db.SetSettingSoon("music_balance", value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Where the videos are saved.</summary>
    [ObservableProperty] private string _moviesFolder;

    partial void OnMoviesFolderChanged(string value) => _host.Db.SetSettingSoon("movies_folder", value);

    private static string DefaultMoviesFolder()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (videos.Length == 0) videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        return Path.Combine(videos, "MomentFinder");
    }

    /// <summary>When the shots are from, for the title picture: a month, a year, or the years from and to.</summary>
    internal static string When(IReadOnlyList<Shot> shots)
    {
        if (shots.Count == 0) return "";
        var (first, last) = (shots.Min(s => s.Item.Taken), shots.Max(s => s.Item.Taken));
        return first.Year != last.Year ? $"{first.Year} - {last.Year}"
            : first.Month != last.Month ? first.Year.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : first.ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The shots shown become a video file: made in the background (its card shows how far it is), saved to the
    /// videos' folder under its title. Nothing is asked: the music folder and the videos' folder are set once.
    /// </summary>
    [RelayCommand]
    private void MakeVideo()
    {
        var shots = Shots.Select(t => t.Shot).ToList();
        if (shots.Count == 0) return;
        var title = MovieTitle.Trim();
        var name = string.Concat((title.Length > 0 ? title : $"Memories {DateTime.Now:yyyy-MM-dd HHmm}").Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        var file = Path.Combine(MoviesFolder, name + ".mp4");
        for (var n = 2; File.Exists(file) || Movies.Rows.Any(r => r.Open && r.OutFile == file); n++)
            file = Path.Combine(MoviesFolder, $"{name} ({n}).mp4");
        var spec = MovieSpec.Of(shots) with { Title = title, MusicFolder = HasMusic ? MusicFolder : null, Seed = Environment.TickCount, Prepare360 = Prepare360,
            MusicBalance = MusicBalance };
        var work = _host.Movies.NewWorkDir();
        if (title.Length > 0)
            try
            {
                // On the first shot's picture, blurred: the title belongs to this movie.
                var picture = Path.Combine(work, "title.png");
                Services.MovieTitle.Save(title, When(shots), Thumbnails.ExistingPath(shots[0].Item.Id), picture);
                spec = spec with { TitleImage = picture };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Without its title picture rather than not at all.
            }
        _host.Movies.Add(name, spec, file, work);
    }

    // ---- opening the page ----

    /// <summary>The choices of the last time.</summary>
    private void Load()
    {
        MemoriesOptions? saved = null;
        try
        {
            if (_host.Db.GetSetting("memories_options") is { Length: > 0 } json) saved = JsonSerializer.Deserialize<MemoriesOptions>(json);
        }
        catch (JsonException)
        {
            // Written by another version: the choices start anew.
        }
        _setting = true;
        var o = saved ?? new MemoriesOptions();
        var names = _host.People.ListPersons().ToDictionary(p => p.Id);
        foreach (var id in o.PersonIds)
            if (names.TryGetValue(id, out var p)) Who.Add(new MemoriesPerson(p.Id, p.Name, p.MediaCount));
        Together = o.Together;
        Show = o.Show;
        Order = o.Order;
        Length = o.Length;
        PerYearMinutes = o.PerYearMinutes;
        TotalMinutes = o.TotalMinutes;
        PhotoSeconds = o.PhotoSeconds;
        MomentSeconds = o.MomentSeconds;
        MinMomentSeconds = o.MinMomentSeconds;
        Prepare360 = o.Prepare360;
        HolderPart = o.HolderPart;
        _savedPlace = (o.SourceId, o.Folder ?? "");
        _savedFolders = o.Folders;
        _savedYears = (o.FromYear, o.ToYear);
        _setting = false;
    }

    private (long? SourceId, string Folder)? _savedPlace;
    private IReadOnlyList<FolderRef>? _savedFolders;
    private (int? From, int? To)? _savedYears;

    /// <summary>
    /// The page is shown: the people, places and years of the library as they are now, and the proposal for the
    /// choices. With a person: the memories of that person; with a folder (or several): of that folder (nobody
    /// chosen, a few minutes of the best of it).
    /// </summary>
    public void Open(long? personId = null, long? sourceId = null, string? folder = null, IReadOnlyList<FolderRef>? folders = null)
    {
        _setting = true;
        _opening = true;
        if (folders is { Count: 1 }) (sourceId, folder, folders) = (folders[0].SourceId, folders[0].Folder, null);
        // Opened for somebody or a folder: the title is theirs again.
        if (personId != null || sourceId != null || folders != null) _titleByHand = false;
        RefreshPeople();
        RefreshPlaces();
        _setting = true;
        var years = _host.Repo.Years() ?? (DateTime.Now.Year, DateTime.Now.Year);
        // The years not narrowed follow the library; narrowed ones stay as chosen.
        var fromOpen = FromYear <= MinYear || FromYear == 0;
        var toOpen = ToYear >= MaxYear || ToYear == 0;
        (MinYear, MaxYear) = years;
        if (_savedYears is { } saved)
        {
            (fromOpen, toOpen) = (saved.From == null, saved.To == null);
            if (saved.From is { } f) FromYear = f;
            if (saved.To is { } t) ToYear = t;
            _savedYears = null;
        }
        if (fromOpen) FromYear = MinYear;
        if (toOpen) ToYear = MaxYear;
        FromYear = Math.Clamp(FromYear, MinYear, MaxYear);
        ToYear = Math.Clamp(ToYear, FromYear, MaxYear);
        if (_savedPlace is { } place)
        {
            Place = _savedFolders is { Count: > 1 } savedFolders ? PlaceOf(savedFolders) : PlaceOf(place.SourceId, place.Folder);
            _savedPlace = null;
            _savedFolders = null;
        }
        if (personId is { } id && _host.People.ListPersons().FirstOrDefault(p => p.Id == id) is { } person)
        {
            // Their memories: everywhere and from all the years, whatever place was looked at before.
            Who.Clear();
            Who.Add(new MemoriesPerson(person.Id, person.Name, person.MediaCount));
            RefreshPeople();
            Place = Places[0];
            (FromYear, ToYear) = (MinYear, MaxYear);
        }
        if (sourceId != null || folders is { Count: > 1 })
        {
            Who.Clear();
            RefreshPeople();
            Place = folders is { Count: > 1 } ? PlaceOf(folders) : PlaceOf(sourceId!.Value, folder ?? "");
            (FromYear, ToYear) = (MinYear, MaxYear);
            Length = MemoriesLength.InTotal;
            TotalMinutes = 3;
        }
        SuggestTitle();
        _opening = false;
        _setting = false;
        _host.Db.SetSettingSoon("memories_options", JsonSerializer.Serialize(Options()));
        _ = BuildAsync();
    }

    /// <summary>The page is being opened: the choices are set without saving each, and the title follows them once at the end.</summary>
    private bool _opening;
}
