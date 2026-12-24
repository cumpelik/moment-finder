using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MomentFinder.App.ViewModels;
using MomentFinder.Library;

namespace MomentFinder.App.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _vm;

    private readonly TileGridLayout _tileLayout = new();
    private PreviewMode _layoutMode = PreviewMode.Window;

    public MainWindow()
    {
        InitializeComponent();
        // Which version runs is in sight: after an update the title says the new one.
        Title = MomentFinder.App.Services.AppVersion.Title;
        Repeater.Layout = _tileLayout;
        Repeater.ItemTemplate = new TileTemplates((IDataTemplate)Resources["TileTemplate"]!, (IDataTemplate)Resources["GroupTitleTemplate"]!);
        Repeater.ElementPrepared += OnTilePrepared;
        Repeater.ElementClearing += OnTileClearing;
        Repeater.Tapped += OnTileTapped;
        Repeater.DoubleTapped += OnTileDoubleTapped;
        Preview.FullScreenRequested += OnPanelFullScreen;
        Preview.KeyboardWanted += () => GridScroll.Focus();
        PreviewSplitter.DragCompleted += OnPreviewSplitterDragged;
        TreeSplitter.DragCompleted += (_, _) =>
        {
            if (_vm?.ShowGroupTree == true) _vm.SaveSize("group_tree_width", TreeSplit.ColumnDefinitions[0].ActualWidth);
        };
        SidebarSplitter.DragCompleted += (_, _) =>
        {
            if (_vm?.SidebarVisible == true) _vm.SaveSize("sidebar_width", MainSplit.ColumnDefinitions[0].ActualWidth);
        };
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        GridScroll.AddHandler(PointerPressedEvent, OnGridPointerPressed, RoutingStrategies.Tunnel);
        GridScroll.AddHandler(PointerMovedEvent, OnGridPointerMoved, RoutingStrategies.Tunnel);
        GridScroll.AddHandler(PointerReleasedEvent, (_, _) => _tilePress = null, RoutingStrategies.Tunnel);
        // Files and folders dragged in from the file manager are uploaded to a folder in the cloud.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Browser.ConnectRequested += () =>
        {
            if (_vm != null) ShowOverlay(new ConnectStoragePanel(_vm.CreateConnectStorageViewModel()));
        };
        // A tab of what was chosen goes away with it (another folder, the panel closed): Home shows instead of nothing.
        foreach (var tab in Ribbon.Items.OfType<TabItem>())
            tab.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty && !tab.IsVisible && ReferenceEquals(Ribbon.SelectedItem, tab)) Ribbon.SelectedIndex = 0;
            };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null)
        {
            _vm.PlayerRequested -= OpenPlayer;
            _vm.MemoriesPlayerRequested -= OpenMemoriesPlayer;
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.ResultsReset -= OnResultsReset;
            _vm.LibraryCopy.RestartRequested -= Restart;
            _vm.Downloads.ShowRequested -= OnShowDownload;
        }
        _vm = DataContext as MainViewModel;
        if (_vm == null) return;
        _vm.PlayerRequested += OpenPlayer;
        _vm.MemoriesPlayerRequested += OpenMemoriesPlayer;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.ResultsReset += OnResultsReset;
        _vm.LibraryCopy.RestartRequested += Restart;
        _vm.Downloads.ShowRequested += OnShowDownload;
        _activityPage = new ActivityPanel(_vm.Activity);
        ActivityHost.Content = _activityPage;
        MemoriesHost.Content = new MemoriesPanel(_vm.Memories);
        ShowGridItems();
        ApplyTileSize();
        ApplySidebar();
        ApplySidebarSelection();
        ApplyGroupTree();
        // After the first layout, so one row of thumbnails can be measured.
        Avalonia.Threading.Dispatcher.UIThread.Post(ApplyPreviewPanel, DispatcherPriority.Loaded);
    }

    /// <summary>A library copied from another computer takes its place at the start: this one ends and a new one opens.</summary>
    private static void Restart() => MomentFinder.App.Restart.Now();

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.TileSize)) ApplyTileSize();
        if (e.PropertyName == nameof(MainViewModel.GridItems)) ShowGridItems();
        if (e.PropertyName is nameof(MainViewModel.ShowPreviewPanel) or nameof(MainViewModel.PreviewMode)) ApplyPreviewPanel();
        if (e.PropertyName == nameof(MainViewModel.SidebarVisible)) ApplySidebar();
        if (e.PropertyName == nameof(MainViewModel.SelectedSidebarItem)) ApplySidebarSelection();
        if (e.PropertyName == nameof(MainViewModel.ShowGroupTree)) ApplyGroupTree();
        // The page Memories has its own tab: shown with it (Home's buttons are for the photos, not there).
        if (e.PropertyName == nameof(MainViewModel.IsMemoriesMode) && _vm?.IsMemoriesMode == true)
            Dispatcher.UIThread.Post(() => Ribbon.SelectedItem = MemoriesTab, DispatcherPriority.Loaded);
    }

    private void OnResultsReset()
    {
        GridScroll.Offset = default;
        // Other results: the panel's item may not be among them.
        ClosePanelPlayer();
    }

    private void ApplyTileSize() => ApplyLayouts();

    /// <summary>The layout and the repeater get the same list at once: the layout knows where its groups are.</summary>
    private void ShowGridItems()
    {
        _tileLayout.Items = _vm!.GridItems;
        Repeater.ItemsSource = _vm.GridItems;
    }

    private PreviewMode LayoutMode => _vm is { ShowPreviewPanel: true } vm ? vm.PreviewMode : PreviewMode.Window;

    /// <summary>
    /// Window: a grid of tiles of the slider's size. Below: one row scrolling sideways, the tiles as high as
    /// the strip. Right: one column, the tiles as wide as it. The layout scales the tiles to the space itself,
    /// so dragging the splitter or resizing the window just makes them bigger or smaller.
    /// </summary>
    private void ApplyLayouts()
    {
        if (_vm == null) return;
        var mode = LayoutMode;
        if (mode != _layoutMode)
        {
            _layoutMode = mode;
            var below = mode == PreviewMode.Below;
            GridScroll.HorizontalScrollBarVisibility = below ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            GridScroll.VerticalScrollBarVisibility = below ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        }
        _tileLayout.Mode = mode switch
        {
            PreviewMode.Below => TileGridLayout.Arrangement.Row,
            PreviewMode.Right => TileGridLayout.Arrangement.Column,
            _ => TileGridLayout.Arrangement.Grid,
        };
        _tileLayout.TileSize = _vm.TileSize;
    }

    // ---- grid ----

    private static TileViewModel? TileOf(RoutedEventArgs e) =>
        (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("tile"))?.DataContext as TileViewModel;

    private void OnTileTapped(object? sender, TappedEventArgs e)
    {
        if (_vm == null || TileOf(e) is not { } tile) return;
        var toggle = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var range = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _vm.Select(tile, toggle, range);
        if (!toggle && !range) ShowInPanel(tile);
        GridScroll.Focus();
    }

    private void OnTilePlay(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && (sender as Control)?.DataContext is TileViewModel tile) _vm.Open(tile);
    }

    private void OnTileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm != null && TileOf(e) is { } tile) _vm.Open(tile);
    }

    /// <summary>Up / Down: the tile above or under it, also across the groups' titles.</summary>
    private TileViewModel? MoveRow(int direction, bool extend)
    {
        var grid = _vm!.GridItems;
        if (_vm.AnchorIndex < 0 || grid.Count == 0) return _vm.MoveSelection(0, extend);
        return _vm.MoveSelectionTo(grid.ShownIndexOf(_tileLayout.RowStep(grid.IndexOfShown(_vm.AnchorIndex), direction)), extend);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        // A window over the library has the keyboard: the photos behind it do not move; Escape closes it.
        if (Overlay.IsVisible)
        {
            if (e.Key == Key.Escape && OverlayHost.Content is IOverlayPanel panel)
            {
                panel.Close();
                e.Handled = true;
            }
            return;
        }
        // Typing in the search box (or another text field) is not a shortcut; in the groups' tree the arrows move in the tree.
        if (e.Source is TextBox || e.Source is NumericUpDown || e.Source is AutoCompleteBox) return;
        if ((e.Source as Visual)?.FindAncestorOfType<TreeView>(includeSelf: true) != null) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (_vm.IsReviewMode)
        {
            switch (e.Key)
            {
                case Key.Y: _vm.People.ReviewYesCommand.Execute(null); break;
                case Key.N: _vm.People.ReviewNoCommand.Execute(null); break;
                case Key.S: _vm.People.ReviewSkipCommand.Execute(null); break;
                case Key.A: _vm.People.ReviewCrossAllCommand.Execute(null); break;
                case Key.Left: _vm.People.ReviewMove(-1); break;
                case Key.Right: _vm.People.ReviewMove(1); break;
                case Key.Space or Key.X: _vm.People.ReviewToggleCurrent(); break;
                case Key.W or Key.Enter: OpenReviewPhoto(); break;
                case Key.O: _ = ReviewOtherAsync(_vm.People.ReviewCurrent); break;
                default: return;
            }
            e.Handled = true;
            return;
        }
        if (_vm.IsMemoriesMode)
        {
            // The photos' keys have nothing to act on here; P plays what the page shows.
            if (e.Key != Key.P) return;
            _vm.Memories.PlayCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (_vm.ShowPersonFaces && e.Key == Key.Delete)
        {
            _vm.People.RejectSelectedCommand.Execute(null);
            e.Handled = true;
            return;
        }
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        TileViewModel? moved = null;
        switch (e.Key)
        {
            case Key.Left when ctrl && _vm.IsBucketScope:
                _vm.MoveSelectionInBucket(-1);
                break;
            case Key.Right when ctrl && _vm.IsBucketScope:
                _vm.MoveSelectionInBucket(1);
                break;
            case Key.Left: moved = _vm.MoveSelection(-1, shift); break;
            case Key.Right: moved = _vm.MoveSelection(1, shift); break;
            case Key.Up: moved = MoveRow(-1, shift); break;
            case Key.Down: moved = MoveRow(1, shift); break;
            case Key.Home: moved = _vm.MoveSelectionTo(0, shift); break;
            case Key.End: moved = _vm.MoveSelectionTo(_vm.Shown.Count - 1, shift); break;
            case Key.Enter when _vm.AnchorTile is { } tile:
                _vm.Open(tile);
                break;
            // With the panel: space plays / pauses it, I shows who is who in it.
            case Key.Space when _panelPlayer != null:
                _panelPlayer.TogglePlay();
                break;
            case Key.OemOpenBrackets when _panelPlayer != null:
                _panelPlayer.StepRate(-1);
                break;
            case Key.OemCloseBrackets when _panelPlayer != null:
                _panelPlayer.StepRate(1);
                break;
            case Key.L when _panelPlayer != null:
                _panelPlayer.ToggleLoop();
                break;
            case Key.OemPeriod when _panelPlayer != null:
                _panelPlayer.NextFrame();
                break;
            case Key.I when _panelPlayer != null:
                _panelPlayer.ShowPeople = !_panelPlayer.ShowPeople;
                break;
            case Key.R when _panelPlayer != null && !ctrl:
                _panelPlayer.Rotate(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -90 : 90);
                break;
            case Key.A when ctrl:
                _vm.SelectAll();
                break;
            case Key.F when ctrl:
                SearchBox.Focus();
                SearchBox.SelectAll();
                break;
            case Key.B:
                _vm.AddSelectionToBucketCommand.Execute(null);
                break;
            case Key.Delete when _vm.IsBucketScope:
                _vm.RemoveSelectionFromBucketCommand.Execute(null);
                break;
            case Key.Delete when _vm.IsCloudScope:
                OnDeleteSelection(null, e);
                break;
            case Key.P:
                _vm.PlayAllCommand.Execute(null);
                break;
            case Key.S when ctrl:
                OnDownloadSelection(null, e);
                break;
            case Key.S:
                _vm.ShuffleCommand.Execute(null);
                break;
            default:
                return;
        }
        e.Handled = true;
        if (moved != null)
        {
            BringIntoView(moved);
            if (!shift) ShowInPanel(moved);
        }
    }

    /// <summary>Scrolls to the tile: the layout knows its place without creating it.</summary>
    private void BringIntoView(TileViewModel tile)
    {
        if (_tileLayout.Place(_vm!.GridItems.IndexOf(tile)) is { } place) Repeater.BringIntoView(place);
    }

    /// <summary>A tile came on screen (plain grid or a group): load its thumbnail.</summary>
    private void OnTilePrepared(object? sender, ItemsRepeaterElementPreparedEventArgs e) =>
        (e.Element.DataContext as TileViewModel)?.Realize(_vm!.Thumbnails);

    private void OnTileClearing(object? sender, ItemsRepeaterElementClearingEventArgs e) =>
        (e.Element.DataContext as TileViewModel)?.Unrealize();

    /// <summary>A face or figure card came on screen (Who is this, a person's faces): its picture is decoded.</summary>
    private void OnCropPrepared(object? sender, ItemsRepeaterElementPreparedEventArgs e) =>
        (e.Element.DataContext as CropViewModel)?.Show();

    private void OnCropClearing(object? sender, ItemsRepeaterElementClearingEventArgs e) =>
        (e.Element.DataContext as CropViewModel)?.Hide();

    private void OnDateFlyoutOpening(object? sender, EventArgs e) => _vm?.LoadDateChoices();

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vm?.SearchNowCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = "";
            else GridScroll.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            GridScroll.Focus();
            if (_vm?.MoveSelection(0, false) is { } t) BringIntoView(t);
            e.Handled = true;
        }
    }

    private void OnOpenSettings(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) ShowOverlay(new SettingsPanel(_vm));
    }

    // ---- the guide: getting started, and Show me ----

    private void OnOpenGuide(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var panel = new GuidePanel(_vm);
        panel.ShowMe += place => Dispatcher.UIThread.Post(() => ShowMe(place), DispatcherPriority.Background);
        ShowOverlay(panel);
    }

    /// <summary>Goes to the place of a step or a task, says there what to do, and makes what to click blink.</summary>
    private void ShowMe(GuidePlace place)
    {
        if (_vm == null) return;
        var cloudFolder = _vm.FirstCloudFolder;
        _vm.GuideText = MainViewModel.GuideHint(place, _vm.AiInstalled, cloudFolder != null);
        // What is pointed at may be in the left panel, or appear only once the place is shown: looked for after the layout.
        if (place is GuidePlace.AddFolder or GuidePlace.People or GuidePlace.FolderBackup or GuidePlace.Bucket ||
            place is GuidePlace.Upload or GuidePlace.MoveDelete && cloudFolder == null)
            _vm.SidebarVisible = true;
        Control? target = null;
        switch (place)
        {
            case GuidePlace.AddFolder:
                Later(() =>
                {
                    if (HeaderButton(SidebarKind.Source) is not { } add) return;
                    Point(add);
                    OpenAddMenu(add);
                });
                return;
            case GuidePlace.Reading:
                target = _vm.CanDownloadModel ? DownloadButton : IndexerLine;
                break;
            case GuidePlace.People when _vm.PeopleEntry is { } people:
                _vm.SelectedSidebarItem = people;
                Later(() => Point(Sidebar.ContainerFromItem(people)));
                return;
            case GuidePlace.People:
                // No people yet without the AI: the download first.
                _vm.GuideText = MainViewModel.GuideHint(GuidePlace.Reading, _vm.AiInstalled, false);
                target = _vm.CanDownloadModel ? DownloadButton : IndexerLine;
                break;
            case GuidePlace.FolderBackup:
                Later(() =>
                {
                    var folder = _vm.FolderWithoutCloud;
                    Point(folder == null ? HeaderButton(SidebarKind.Source)
                        : Sidebar.ContainerFromItem(folder)?.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("sourcecloud")));
                });
                return;
            case GuidePlace.LibraryCloud:
                OnOpenSettings(null, new RoutedEventArgs());
                _vm.GuideText = "";
                return;
            case GuidePlace.OtherComputer:
                OnCopyLibraryHere(null, new RoutedEventArgs());
                _vm.GuideText = "";
                return;
            case GuidePlace.CloudJobs:
                OnShowCloudJobs(null, new RoutedEventArgs());
                _vm.GuideText = "";
                return;
            case GuidePlace.Search:
                SearchBox.Focus();
                target = SearchBox;
                break;
            case GuidePlace.Bucket:
                Later(() => Point(HeaderButton(SidebarKind.Bucket)));
                return;
            case GuidePlace.Upload or GuidePlace.MoveDelete when cloudFolder == null:
                Later(() => Point(HeaderButton(SidebarKind.Source)));
                return;
            case GuidePlace.Upload:
                // The folder in the cloud shown now, or the first one.
                var folder = _vm.CurrentScope is { Kind: SidebarKind.Source, CanUpload: true } here ? here : cloudFolder!;
                if (!_vm.ShowUploadPanel) _vm.OpenUpload((folder.Id, folder.Folder));
                Later(() => Point(UploadPane));
                return;
            case GuidePlace.MoveDelete:
                if (_vm.CurrentScope is not { CanUpload: true }) _vm.SelectedSidebarItem = cloudFolder;
                Ribbon.SelectedIndex = 0;
                Later(() => Point(HomeCloudGroup));
                return;
        }
        Point(target);
    }

    /// <summary>After the place is laid out: what is pointed at exists only then.</summary>
    private static void Later(Action action) => Dispatcher.UIThread.Post(action, DispatcherPriority.Loaded);

    /// <summary>The + of a part of the left panel (SOURCES, BUCKETS).</summary>
    private Button? HeaderButton(SidebarKind section) =>
        _vm?.SidebarItems.OfType<SidebarHeader>().FirstOrDefault(h => h.Section == section) is { } header
            ? Sidebar.ContainerFromItem(header)?.GetVisualDescendants().OfType<Button>().FirstOrDefault()
            : null;

    private Control? _pointed;
    private DispatcherTimer? _blink;

    /// <summary>A frame around what to click, blinking for a few seconds.</summary>
    private void Point(Control? target)
    {
        _blink?.Stop();
        if (_pointed != null) AdornerLayer.SetAdorner(_pointed, null);
        _pointed = target;
        if (target == null) return;
        target.BringIntoView();
        var frame = new Border
        {
            BorderBrush = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#F59E0B")),
            BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(6), Margin = new Thickness(-4), IsHitTestVisible = false,
        };
        AdornerLayer.SetIsClipEnabled(frame, false);
        AdornerLayer.SetAdorner(target, frame);
        var ticks = 0;
        _blink = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Normal, (_, _) =>
        {
            frame.Opacity = ++ticks % 2 == 0 ? 1 : 0.2;
            if (ticks < 14) return;
            _blink!.Stop();
            AdornerLayer.SetAdorner(target, null);
            if (_pointed == target) _pointed = null;
        });
        _blink.Start();
    }

    private void OnCopyLibraryHere(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var panel = new SettingsPanel(_vm);
        ShowOverlay(panel);
        panel.ShowCopySection();
    }

    // ---- player ----

    private PlayerViewModel? _panelPlayer;
    /// <summary>What the panel showed before it closed (faces view, another mode), shown again when it comes back.</summary>
    private long? _lastPanelItem;

    protected override void OnClosed(EventArgs e)
    {
        ClosePanelPlayer();
        base.OnClosed(e);
    }

    private void OpenPlayer(PlayerViewModel player, bool inWindow)
    {
        if (!inWindow && _vm is { ShowPreviewPanel: true })
        {
            SetPanelPlayer(player);
            return;
        }
        // Full screen over the panel: the panel stops meanwhile.
        _panelPlayer?.Pause();
        var window = new PlayerWindow { DataContext = player };
        window.Closed += (_, _) =>
        {
            // Back in the grid on the item the viewer ended on; the panel continues where the window was.
            var id = player.Current.Item.Id;
            var position = player.PositionMs;
            player.Dispose();
            if (_panelPlayer is { } panel && panel.Current.Item.Id == id && position > 0) panel.ContinueAt(position);
            if (_vm?.Tiles.FirstOrDefault(t => t.Item.Id == id) is { } tile)
            {
                _vm.Select(tile, false, false);
                BringIntoView(tile);
            }
            Activate();
            GridScroll.Focus();
        };
        window.Show(this);
    }

    /// <summary>The memories show, full screen over the library; what it could not play is said on the page after it.</summary>
    private void OpenMemoriesPlayer(MemoriesPlayerViewModel player, IReadOnlyList<MomentFinder.Memories.Shot> shots)
    {
        _panelPlayer?.Pause();
        var window = new MemoriesWindow { DataContext = player };
        int? inViewer = null;
        player.ViewerRequested += index =>
        {
            inViewer = index;
            window.Close();
        };
        window.Closed += (_, _) =>
        {
            var leftOut = player.LeftOut.ToList();
            player.Dispose();
            _vm?.Memories.Played(leftOut);
            Activate();
            if (inViewer is { } index) _vm?.OpenMemoriesInViewer(shots, index);
        };
        window.Show(this);
    }

    /// <summary>
    /// A click or an arrow in the grid: the panel shows that item (it only moves when the results are the same).
    /// When the panel itself was just asked for, nobody said play: a video waits on its first picture.
    /// </summary>
    private void ShowInPanel(TileViewModel tile, bool hold = false)
    {
        if (_vm is not { ShowPreviewPanel: true }) return;
        var index = _vm.Shown.IndexOf(tile);
        if (index < 0) return;
        if (_panelPlayer != null && _panelPlayer.Plays(_vm.Shown)) _panelPlayer.GoTo(index);
        else
        {
            // Other results: a paused panel stays paused.
            var paused = _panelPlayer?.StaysPaused == true;
            SetPanelPlayer(_vm.CreatePreview(index), paused, hold && tile.IsVideo);
        }
    }

    private void SetPanelPlayer(PlayerViewModel player, bool staysPaused = false, bool hold = false)
    {
        ClosePanelPlayer();
        player.StaysPaused = staysPaused;
        if (hold) player.PauseOnOpen = true;
        _panelPlayer = player;
        if (_vm != null) _vm.PanelPlayer = player;
        player.PropertyChanged += OnPanelPlayerChanged;
        player.CloseRequested += ClosePanelPlayer;
        Preview.DataContext = player;
        Preview.Docked = true;
        Preview.IsVisible = true;
        player.Start();
    }

    private void ClosePanelPlayer()
    {
        if (_panelPlayer is not { } old) return;
        _panelPlayer = null;
        if (_vm != null) _vm.PanelPlayer = null;
        _lastPanelItem = old.Current.Item.Id;
        old.PropertyChanged -= OnPanelPlayerChanged;
        old.CloseRequested -= ClosePanelPlayer;
        Preview.IsVisible = false;
        Preview.DataContext = null;
        old.Dispose();
    }

    /// <summary>Previous / next in the panel (or its slideshow): the grid selects the same item.</summary>
    private void OnPanelPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlayerViewModel.Index) || _vm == null || _panelPlayer == null) return;
        var id = _panelPlayer.Current.Item.Id;
        if (_vm.Tiles.FirstOrDefault(t => t.Item.Id == id) is not { } tile || tile.IsSelected && _vm.SelectedTiles().Count() == 1) return;
        _vm.Select(tile, false, false);
        BringIntoView(tile);
    }

    /// <summary>
    /// Below: one row of thumbnails, the viewer takes the rest. Right: one column of thumbnails. The splitter
    /// changes it and the size the user dragged is kept.
    /// </summary>
    private void ApplyPreviewPanel()
    {
        if (_vm == null) return;
        var mode = _vm.ShowPreviewPanel ? _vm.PreviewMode : PreviewMode.Window;
        var rows = BrowseArea.RowDefinitions;
        var cols = BrowseArea.ColumnDefinitions;
        var star = new GridLength(1, GridUnitType.Star);
        var none = new GridLength(0);
        switch (mode)
        {
            case PreviewMode.Below:
                rows[0].Height = new GridLength(_vm.SavedSize("preview_below_size") ?? OneRowHeight());
                rows[2].Height = star;
                cols[0].Width = star;
                cols[2].Width = none;
                Place(PreviewSplitter, 1, 0);
                Place(PreviewHost, 2, 0);
                PreviewSplitter.ResizeDirection = GridResizeDirection.Rows;
                (PreviewSplitter.Width, PreviewSplitter.Height) = (double.NaN, 6);
                break;
            case PreviewMode.Right:
                cols[0].Width = new GridLength(_vm.SavedSize("preview_right_size") ?? OneColumnWidth());
                cols[2].Width = star;
                rows[0].Height = star;
                rows[2].Height = none;
                Place(PreviewSplitter, 0, 1);
                Place(PreviewHost, 0, 2);
                PreviewSplitter.ResizeDirection = GridResizeDirection.Columns;
                (PreviewSplitter.Width, PreviewSplitter.Height) = (6, double.NaN);
                break;
            default:
                rows[0].Height = star;
                rows[2].Height = none;
                cols[0].Width = star;
                cols[2].Width = none;
                ClosePanelPlayer();
                ApplyLayouts();
                return;
        }
        ApplyLayouts();
        var again = _vm.AnchorTile ?? _vm.Tiles.FirstOrDefault(t => t.Item.Id == _lastPanelItem);
        if (again != null && _vm.AnchorTile == null) _vm.Select(again, false, false);
        if (again is { } tile)
        {
            ShowInPanel(tile, hold: true);
            Avalonia.Threading.Dispatcher.UIThread.Post(() => BringIntoView(tile), DispatcherPriority.Background);
        }
    }

    private static void Place(Control c, int row, int column)
    {
        Grid.SetRow(c, row);
        Grid.SetColumn(c, column);
    }

    /// <summary>The height of one row of thumbnails as laid out now (with a group title when grouped).</summary>
    private double OneRowHeight()
    {
        var tile = Repeater.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("tile"))?.Bounds.Height;
        var height = (tile is > 0 ? tile.Value : _vm!.TileSize) + GridScroll.Padding.Top + GridScroll.Padding.Bottom + 4;
        return _vm!.IsGrouped ? height + 30 : height;
    }

    private double OneColumnWidth() => _vm!.TileSize + GridScroll.Padding.Left + GridScroll.Padding.Right + 16;

    private void OnPreviewSplitterDragged(object? sender, VectorEventArgs e)
    {
        if (_vm == null) return;
        if (_vm.PreviewMode == PreviewMode.Below) _vm.SaveSize("preview_below_size", BrowseArea.RowDefinitions[0].ActualHeight);
        if (_vm.PreviewMode == PreviewMode.Right) _vm.SaveSize("preview_right_size", BrowseArea.ColumnDefinitions[0].ActualWidth);
    }

    private void ApplySidebar()
    {
        if (_vm == null) return;
        // Narrower than this the names would not fit; to get rid of it, it is hidden with the button.
        const double minWidth = 180;
        var column = MainSplit.ColumnDefinitions[0];
        column.MinWidth = _vm.SidebarVisible ? minWidth : 0;
        column.Width = _vm.SidebarVisible ? new GridLength(Math.Max(minWidth, _vm.SavedSize("sidebar_width") ?? 250)) : new GridLength(0);
    }

    private bool _selectingSidebar;

    /// <summary>
    /// The left panel is two lists (the people's names scroll by themselves) with one selection between them; in the
    /// upper one several folders can be chosen together.
    /// </summary>
    private void ApplySidebarSelection()
    {
        if (_vm == null) return;
        var selected = _vm.SelectedSidebarItem;
        _selectingSidebar = true;
        try
        {
            Sidebar.SelectedItem = selected != null && _vm.SidebarItems.Contains(selected) ? selected : null;
            if (_vm.IsSeveralFolders)
                foreach (var folder in _vm.ScopeFolders)
                    if (!ReferenceEquals(folder, selected) && _vm.SidebarItems.Contains(folder)) Sidebar.SelectedItems?.Add(folder);
            SidebarPeople.SelectedItem = selected is SidebarEntry entry && _vm.SidebarPeople.Contains(entry) ? entry : null;
        }
        finally
        {
            _selectingSidebar = false;
        }
    }

    private void OnSidebarSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_selectingSidebar || _vm == null) return;
        if (sender != Sidebar)
        {
            if (e.AddedItems.Count > 0) _vm.SelectedSidebarItem = e.AddedItems[0];
            return;
        }
        var chosen = Sidebar.SelectedItems?.OfType<SidebarEntry>().ToList() ?? [];
        var added = e.AddedItems.OfType<object>().LastOrDefault();
        var folders = chosen.Where(c => c.Kind == SidebarKind.Source).ToList();
        // Folders chosen with Ctrl or Shift go together; anything else (or a title) is chosen alone.
        if (folders.Count > 0 && (folders.Count == chosen.Count || added is SidebarEntry { Kind: SidebarKind.Source } or SidebarHeader or null))
        {
            var first = _vm.CurrentScope is { Kind: SidebarKind.Source } scope && folders.FirstOrDefault(scope.SamePlace) is { } still ? still
                : added as SidebarEntry is { Kind: SidebarKind.Source } one ? one : folders[0];
            _vm.ChooseFolders(first, folders);
            // A title or another place clicked with Ctrl does not stay chosen among the folders.
            if (folders.Count != Sidebar.SelectedItems?.Count) ApplySidebarSelection();
        }
        else if (added != null) _vm.SelectedSidebarItem = added;
        // Nothing left chosen (Ctrl on the last one): it stays as it was. (While the list is made anew nothing is chosen.)
        else if (chosen.Count == 0 && _vm.SelectedSidebarItem != null) ApplySidebarSelection();
    }

    /// <summary>The groups' tree takes the width it was dragged to, or none when it is off.</summary>
    private void ApplyGroupTree()
    {
        if (_vm == null) return;
        const double minWidth = 160;
        var column = TreeSplit.ColumnDefinitions[0];
        column.MinWidth = _vm.ShowGroupTree ? minWidth : 0;
        column.Width = _vm.ShowGroupTree ? new GridLength(Math.Max(minWidth, _vm.SavedSize("group_tree_width") ?? 260)) : new GridLength(0);
    }

    private void OnPanelFullScreenClick(object? sender, RoutedEventArgs e) => OnPanelFullScreen();

    /// <summary>The panel's full screen button: the same item in the full screen viewer.</summary>
    private void OnPanelFullScreen()
    {
        if (_vm == null || _panelPlayer == null) return;
        var id = _panelPlayer.Current.Item.Id;
        if (_vm.Tiles.FirstOrDefault(t => t.Item.Id == id) is { } tile)
            _vm.OpenAt(tile, _panelPlayer.PositionMs, paused: _panelPlayer.IsVideo && !_panelPlayer.IsRunning);
    }

    // ---- sidebar ----

    private async void OnHeaderAdd(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || (sender as Control)?.DataContext is not SidebarHeader header) return;
        if (header.Section == SidebarKind.Source) OpenAddMenu((Control)sender!);
        else await NewBucketAsync();
    }

    private async void OnNewBucket(object? sender, RoutedEventArgs e) => await NewBucketAsync();

    private async Task NewBucketAsync()
    {
        var name = await Dialogs.PromptAsync(this, "New bucket", "Name (e.g. Photo book 2025)", "Photo book");
        if (!string.IsNullOrWhiteSpace(name)) _vm?.CreateBucket(name);
    }

    /// <summary>What can be added as a source: a folder here, one in the cloud, the Apple Photos library.</summary>
    private void OpenAddMenu(Control at)
    {
        if (_vm == null) return;
        var menu = new ContextMenu();
        var folder = new MenuItem { Header = "Folder..." };
        folder.Click += async (_, _) => await AddSourceAsync();
        menu.Items.Add(folder);
        var inCloud = new MenuItem { Header = "Folder in the cloud..." };
        inCloud.Click += OnAddCloudFolder;
        menu.Items.Add(inCloud);
        if (_vm.HasApplePhotos)
        {
            var photos = new MenuItem { Header = "Apple Photos library" };
            photos.Click += OnAddApplePhotos;
            menu.Items.Add(photos);
        }
        menu.Open(at);
    }

    private void OnAddCloudFolder(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) ShowOverlay(new AddCloudFolderPanel(_vm.CreateAddCloudFolderViewModel()));
    }

    private void OnAddApplePhotos(object? sender, RoutedEventArgs e) => _vm?.AddApplePhotos();

    private void OnSelectAll(object? sender, RoutedEventArgs e)
    {
        _vm?.SelectAll();
        GridScroll.Focus();
    }

    private void OnBucketEarlier(object? sender, RoutedEventArgs e) => _vm?.MoveSelectionInBucket(-1);

    private void OnBucketLater(object? sender, RoutedEventArgs e) => _vm?.MoveSelectionInBucket(1);

    private async void OnAddSource(object? sender, RoutedEventArgs e) => await AddSourceAsync();

    private async Task AddSourceAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Folder with photos and videos",
            AllowMultiple = true,
        });
        foreach (var folder in folders)
            if (folder.TryGetLocalPath() is { } path)
                _vm?.AddSource(path);
    }

    /// <summary>The entry a right click menu was opened on; from the ribbon, the one chosen on the left.</summary>
    private SidebarEntry? EntryOf(object? sender) => (sender as Control)?.DataContext as SidebarEntry ?? _vm?.CurrentScope;

    private async void OnRenameEntry(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { } entry) return;
        if (entry.Kind == SidebarKind.Bucket)
        {
            var name = await Dialogs.PromptAsync(this, "Rename bucket", "Name", entry.Name);
            if (!string.IsNullOrWhiteSpace(name)) _vm.RenameBucket(entry, name);
        }
        else if (entry.Kind == SidebarKind.Person)
        {
            var name = await Dialogs.PromptNameAsync(this, "Rename person", _vm.People.PersonNames(), entry.Name);
            if (name != null) _vm.RenamePerson(entry, name);
        }
    }

    // ---- people ----

    private async void OnNameCluster(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || (sender as Control)?.DataContext is not CropViewModel card) return;
        var name = await Dialogs.PromptNameAsync(this, "Who is this?", await _vm.People.AskAsync(card));
        if (name == null) return;
        if (card.FigureKey != null) _vm.People.NameFigure(card, name);
        else _vm.People.NameCluster(card, name);
    }

    private void OnIgnoreCluster(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || (sender as Control)?.DataContext is not CropViewModel card) return;
        if (card.FigureKey != null) _vm.People.IgnoreFigure(card);
        else _vm.People.IgnoreCluster(card);
    }

    /// <summary>A figure in its photo or video, with the boxes on, so it is clear who it is.</summary>
    private void OnShowFigure(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && (sender as Control)?.DataContext is CropViewModel card) _vm.OpenMedia(card.MediaId, card.TimeMs, showPeople: true);
    }

    /// <summary>A picture of the review was clicked: it is not the person asked about (clicked again: it is).</summary>
    private void OnReviewTapped(object? sender, TappedEventArgs e)
    {
        if (_vm != null && (sender as Control)?.DataContext is CropViewModel crop) _vm.People.ReviewToggle(crop);
    }

    /// <summary>The pointer came on a picture of the review: its whole photo is shown below.</summary>
    private void OnReviewPointed(object? sender, PointerEventArgs e)
    {
        if (_vm != null && (sender as Control)?.DataContext is CropViewModel crop) _vm.People.ReviewPoint(crop);
    }

    /// <summary>A picture of the review came on screen: its crop is decoded (cut from the thumbnail when missing).</summary>
    private void OnReviewCropShown(object? sender, VisualTreeAttachmentEventArgs e) =>
        ((sender as Control)?.DataContext as CropViewModel)?.Show();

    /// <summary>From a picture's menu, or for the picture shown below.</summary>
    private async void OnReviewOther(object? sender, RoutedEventArgs e) =>
        await ReviewOtherAsync((sender as Control)?.DataContext as CropViewModel ?? _vm?.People.ReviewCurrent);

    private async Task ReviewOtherAsync(CropViewModel? crop)
    {
        if (_vm == null || crop == null) return;
        var name = await Dialogs.PromptNameAsync(this, "Who is it?", await _vm.People.AskReviewAsync(crop));
        if (name != null) _vm.People.ReviewOther(crop, name);
    }

    /// <summary>The photo (or the video at that moment) with all its boxes: from a picture's menu, or the one shown below.</summary>
    private void OnReviewWholePhoto(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && (sender as Control)?.DataContext is CropViewModel crop) _vm.OpenMedia(crop.MediaId, crop.TimeMs, showPeople: true);
        else OpenReviewPhoto();
    }

    private void OnReviewPhotoDoubleTapped(object? sender, TappedEventArgs e) => OpenReviewPhoto();

    private void OpenReviewPhoto()
    {
        if (_vm?.People.ReviewCurrentMoment is { } m) _vm.OpenMedia(m.MediaId, m.TimeMs, showPeople: true);
    }

    private void OnShowClusterPhotos(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && (sender as Control)?.DataContext is CropViewModel card) _vm.OpenMoments(_vm.People.ClusterMoments(card));
    }

    private async void OnFacesSomeoneElse(object? sender, RoutedEventArgs e)
    {
        if (!_vm.People.AnyCropSelected)
        {
            await Dialogs.InfoAsync(this, "It is someone else", "Click the pictures that are another person first (Ctrl or Shift selects more), then this button.");
            return;
        }
        var name = await Dialogs.PromptNameAsync(this, "Who is it?", await _vm.People.AskSelectedAsync());
        if (!string.IsNullOrWhiteSpace(name)) _vm.People.MoveSelectedTo(name);
    }

    private void OnCropTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is CropViewModel crop) crop.IsSelected = !crop.IsSelected;
    }

    /// <summary>Double click on a face: the photo it comes from.</summary>
    private void OnCropDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm != null && (sender as Control)?.DataContext is CropViewModel crop) _vm.OpenMedia(crop.MediaId);
    }

    private void OnRescanEntry(object? sender, RoutedEventArgs e)
    {
        if (EntryOf(sender) is { Kind: SidebarKind.Source } entry) _vm?.Rescan(entry);
    }

    /// <summary>The music folder of Memories, from its tab.</summary>
    private async void OnChooseMusic(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "The folder with your music" });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) _vm.Memories.ChooseMusic(path);
    }

    /// <summary>A folder among several chosen together: its menu offers the memories of all of them.</summary>
    private void OnEntryMenuOpened(object? sender, RoutedEventArgs e)
    {
        // Once open: before, the menu has not taken its row's entry yet.
        if (sender is not ContextMenu { DataContext: SidebarEntry entry } menu || _vm == null) return;
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Tag as string == "memories") is { } item)
            item.Header = entry.Kind == SidebarKind.Source && _vm.ScopeFolders.Any(entry.SamePlace) ? "Memories of these folders" : entry.MemoriesText;
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Tag as string == "prepare") is { } prepare)
            prepare.Header = _vm.PreparePlaces(entry).Count > 1 ? "Prepare these folders for watching..." : "Prepare for watching...";
    }

    /// <summary>
    /// Everything in the folder (or the folders chosen together) brought to this computer in the background, so it
    /// plays without waiting; asked first, with how much it is.
    /// </summary>
    private async void OnPrepare(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { Kind: SidebarKind.Source } entry) return;
        var places = _vm.PreparePlaces(entry);
        if (places.Count == 0) return;
        if (await Dialogs.ConfirmAsync(this, places.Count == 1 ? "Prepare for watching" : "Prepare these folders for watching", _vm.PrepareQuestion(places)))
            _vm.Prepare(places);
    }

    private void OnRelease(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { Kind: SidebarKind.Source } entry) return;
        var places = _vm.PreparePlaces(entry);
        _vm.Release(places.Count > 0 ? places : [new FolderRef(entry.Id, entry.Folder)]);
    }

    /// <summary>The ribbon's button: prepares the place shown (with the folders chosen with it), or releases it.</summary>
    private void OnScopePrepare(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ScopeIsPrepared == true) OnRelease(sender, e);
        else OnPrepare(sender, e);
    }

    /// <summary>The memories of a person or a folder (the one right clicked, or the one chosen on the left): the page opens for it.</summary>
    private void OnEntryMemories(object? sender, RoutedEventArgs e)
    {
        switch (EntryOf(sender))
        {
            case { Kind: SidebarKind.Person } person:
                _vm?.OpenMemories(personId: person.Id);
                break;
            // One of the folders chosen together: all of them.
            case { Kind: SidebarKind.Source } folder when _vm?.ScopeFolders.Any(folder.SamePlace) == true:
                _vm.OpenMemories(folders: _vm.ScopeFolderRefs());
                break;
            case { Kind: SidebarKind.Source } folder:
                _vm?.OpenMemories(sourceId: folder.Id, folder: folder.Folder);
                break;
        }
    }

    /// <summary>A source and the cloud: back it up, clone it there, or give a folder in the cloud a home here.</summary>
    private void OnSourceCloud(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { Kind: SidebarKind.Source or SidebarKind.Clone } entry) return;
        ShowOverlay(new SourceCloudPanel(_vm.CreateSourceCloudViewModel(entry.Id)));
    }

    /// <summary>A window over the library: the photos behind it wait until it is closed.</summary>
    private void ShowOverlay(IOverlayPanel panel)
    {
        panel.Closed += () =>
        {
            Overlay.IsVisible = false;
            OverlayHost.Content = null;
        };
        OverlayHost.Content = panel;
        Overlay.IsVisible = true;
    }

    // ---- read-only sources ----

    private async void OnMakeReadOnly(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { Kind: SidebarKind.Source } entry) return;
        if (await Dialogs.MakeReadOnlyAsync(this, _vm.ReadOnly, entry.Id, entry.Name)) _vm.OnReadOnlyChanged();
    }

    private async void OnTurnReadOnlyOff(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { Kind: SidebarKind.Source } entry) return;
        if (await Dialogs.TurnReadOnlyOffAsync(this, _vm.ReadOnly, entry.Id, entry.Name)) _vm.OnReadOnlyChanged();
    }

    private void OnTurnReadOnlyOn(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { Kind: SidebarKind.Source } entry) return;
        _vm.ReadOnly.TurnOn(entry.Id);
        _vm.OnReadOnlyChanged();
    }

    private async void OnUnprotect(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { Kind: SidebarKind.Source } entry) return;
        if (await Dialogs.UnprotectAsync(this, _vm.ReadOnly, entry.Id, entry.Name)) _vm.OnReadOnlyChanged();
    }

    private async void OnLocateEntry(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { Kind: SidebarKind.Source } entry) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"Where is \"{entry.Name}\" now?" });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) _vm.RelocateSource(entry, path);
    }

    private async void OnRemoveEntry(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { } entry) return;
        switch (entry.Kind)
        {
            case SidebarKind.Source when await Dialogs.ConfirmAsync(this, "Remove source",
                $"Remove \"{entry.Name}\" from the library? The files on the disk stay untouched; thumbnails, analysis and bucket entries of the folder are dropped."):
                _vm.RemoveSource(entry);
                break;
            case SidebarKind.Bucket when await Dialogs.ConfirmAsync(this, "Delete bucket",
                $"Delete the bucket \"{entry.Name}\"? Only the bucket goes away, the photos and videos stay."):
                _vm.DeleteBucket(entry);
                break;
            case SidebarKind.Person when await Dialogs.ConfirmAsync(this, "Forget person",
                $"Forget \"{entry.Name}\"? Their faces become unnamed again; the photos stay."):
                _vm.DeletePerson(entry);
                break;
        }
    }

    // ---- folders that live in the cloud: uploading into them, moving and deleting ----

    private ActivityPanel? _activityPage;

    /// <summary>The uploads and changes in the cloud: in the page of what is going on, brought into sight.</summary>
    private void OnShowCloudJobs(object? sender, RoutedEventArgs e)
    {
        if (!ShowActivityPage()) return;
        _ = _vm!.Activity.Jobs.ReloadAsync();
        _activityPage?.ShowJobs();
    }

    /// <summary>Everything done in the background: now, next and before.</summary>
    private void OnShowActivity(object? sender, RoutedEventArgs e)
    {
        if (ShowActivityPage()) _activityPage?.ShowTop();
    }

    private bool ShowActivityPage()
    {
        if (_vm?.ActivityEntry is not { } entry) return false;
        _vm.SelectedSidebarItem = entry;
        return true;
    }

    /// <summary>The folder a menu was opened on (a source or a folder on the left); from the ribbon, the folder shown.</summary>
    private (long SourceId, string Folder)? HereOf(object? sender) => (sender as Control)?.DataContext switch
    {
        SidebarEntry { CanUpload: true } entry => (entry.Id, entry.Folder),
        MainViewModel vm => vm.CurrentCloudFolder(),
        _ => null,
    };

    /// <summary>The arrow before a source or a folder on the left: its folders open under it, or close.</summary>
    private void OnToggleFolders(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SidebarEntry entry) _vm?.ToggleFolders(entry);
    }

    /// <summary>The upload view opens at that folder: files are dragged into it from the browser.</summary>
    private void OnHereUpload(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && HereOf(sender) is { } where) _vm.OpenUpload(where);
    }

    private async void OnTreeNewFolder(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || HereOf(sender) is not { } where) return;
        var name = await Dialogs.PromptAsync(this, $"New folder in {_vm.PlaceWords(where)}", "Its name (it is made in the cloud with the first file put into it)", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        if (_vm.NewFolder(where, name) is { } error) await Dialogs.InfoAsync(this, "New folder", error);
    }

    private async void OnMoveSelection(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (_vm.SelectionProblem() is { } problem)
        {
            await Dialogs.InfoAsync(this, "Move", problem);
            return;
        }
        ShowOverlay(new CloudPutPanel(_vm.PutMoveSelection()));
    }

    private async void OnDeleteSelection(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (_vm.SelectionProblem() is { } problem)
        {
            await Dialogs.InfoAsync(this, "Delete", problem);
            return;
        }
        var one = _vm.SelectedCount == 1;
        if (!await Dialogs.ConfirmAsync(this, "Delete from the cloud",
                (one ? "Delete the selected photo or video from the cloud? It is" : $"Delete the {_vm.SelectedCount:N0} selected photos and videos from the cloud? They are") +
                " deleted there for good: gone on every computer of the library, and this cannot be undone."))
            return;
        if (_vm.DeleteSelection() is { } error) await Dialogs.InfoAsync(this, "Delete", error);
    }

    private void OnTreeMoveFolder(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && EntryOf(sender) is { CanChangeFolder: true } folder) ShowOverlay(new CloudPutPanel(_vm.PutMoveFolder(folder)));
    }

    private async void OnTreeRenameFolder(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { CanChangeFolder: true } folder) return;
        var name = await Dialogs.PromptAsync(this, "Rename the folder", "Its new name (in the cloud, for every computer of the library)", folder.Name);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == folder.Name) return;
        if (_vm.RenameFolder(folder, name) is { } error) await Dialogs.InfoAsync(this, "Rename the folder", error);
    }

    private async void OnTreeDeleteFolder(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || EntryOf(sender) is not { CanChangeFolder: true } folder) return;
        if (!await Dialogs.ConfirmAsync(this, "Delete the folder from the cloud",
                $"Delete the folder \"{folder.Folder.Replace("/", " / ")}\" from the cloud, with everything in it (its folders inside too, and files MomentFinder does not show)? " +
                "It is deleted there for good: gone on every computer of the library, and this cannot be undone."))
            return;
        if (_vm.DeleteFolder(folder) is { } error) await Dialogs.InfoAsync(this, "Delete the folder", error);
    }

    /// <summary>The right click was on a photo: the menu is about the selection (the clicked photo, when it was not selected).</summary>
    private bool _menuOnTile;

    /// <summary>Photos dragged out of the grid: the selection moves to the folder they are dropped onto (it stays inside the application).</summary>
    private static readonly DataFormat<string> TilesFormat = DataFormat.CreateInProcessFormat<string>("momentfinder-tiles");
    private PointerPressedEventArgs? _tilePress;
    private TileViewModel? _pressedTile;
    private Point _tilePressedAt;

    /// <summary>A photo pressed and pulled away is dragged, with the rest of the selection when it is part of it.</summary>
    private async void OnGridPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_vm == null || _tilePress is not { } press || _pressedTile is not { } tile) return;
        var moved = e.GetPosition(GridScroll) - _tilePressedAt;
        if (Math.Abs(moved.X) < 10 && Math.Abs(moved.Y) < 10) return;
        _tilePress = null;
        if (!tile.IsSelected) _vm.Select(tile, false, false);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(TilesFormat, "selection"));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
    }

    private void OnGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(GridScroll).Properties;
        _tilePress = null;
        if (point.IsLeftButtonPressed && e.KeyModifiers == KeyModifiers.None && TileOf(e) is { } pressed)
        {
            _tilePress = e;
            _pressedTile = pressed;
            _tilePressedAt = e.GetPosition(GridScroll);
        }
        if (!point.IsRightButtonPressed) return;
        var tile = TileOf(e);
        _menuOnTile = tile != null;
        if (_vm != null && tile is { IsSelected: false }) _vm.Select(tile, false, false);
    }

    private void OnTileMenuOpening(object? sender, CancelEventArgs e)
    {
        if (_vm == null || !_menuOnTile)
        {
            e.Cancel = true;
            return;
        }
        // What cannot be done is said, not only greyed: why, and where to do it instead.
        var problem = _vm.SelectionProblem();
        TileMenuMove.IsEnabled = TileMenuDelete.IsEnabled = problem == null;
        TileMenuWhy.IsVisible = problem != null;
        TileMenuWhy.Header = new TextBlock { Text = problem, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 340 };
    }

    /// <summary>
    /// The folder in the cloud under the pointer. Named: a source or a folder on the left (the user pointed at it);
    /// otherwise, over the photos, the folder shown.
    /// </summary>
    private ((long SourceId, string Folder) Where, ListBoxItem? Row, bool Named)? DropTarget(DragEventArgs e)
    {
        if (_vm == null || Overlay.IsVisible) return null;
        foreach (var visual in (e.Source as Visual)?.GetSelfAndVisualAncestors() ?? [])
        {
            if (visual is ListBoxItem { DataContext: SidebarEntry entry } row) return entry.CanUpload ? ((entry.Id, entry.Folder), row, true) : null;
            if (ReferenceEquals(visual, BrowseArea)) return _vm.CurrentCloudFolder() is { } here ? (here, null, false) : null;
        }
        return null;
    }

    private ListBoxItem? _dropRow;

    /// <summary>The folder things would go into shows it, and the upload view says it in words.</summary>
    private void MarkDrop(ListBoxItem? row, string hint)
    {
        if (_vm != null) _vm.DropHint = hint;
        if (ReferenceEquals(_dropRow, row)) return;
        _dropRow?.Classes.Remove("droptarget");
        _dropRow = row;
        row?.Classes.Add("droptarget");
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var target = DropTarget(e);
        if (e.DataTransfer.Contains(TilesFormat))
        {
            // Photos of the library: onto a folder the user points at, when they can be moved at all.
            var move = _vm != null && target is { Named: true } && _vm.SelectionProblem() == null;
            e.DragEffects = move ? DragDropEffects.Move : DragDropEffects.None;
            MarkDrop(move ? target?.Row : null, "");
            return;
        }
        var own = e.DataTransfer.Contains(BrowseDrag.Format);
        // From the browser: onto a folder. From the file manager: anywhere (where it goes is asked when no folder was pointed at).
        var can = _vm != null && !Overlay.IsVisible && (own ? target != null : e.DataTransfer.Contains(DataFormat.File));
        e.DragEffects = can ? DragDropEffects.Copy : DragDropEffects.None;
        MarkDrop(can ? target?.Row : null, can && target is { } t ? $"Drop: it goes into {_vm!.PlaceWords(t.Where)}." : "");
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => MarkDrop(null, "");

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var target = DropTarget(e);
        MarkDrop(null, "");
        if (_vm == null || Overlay.IsVisible) return;
        string? error = null;
        if (e.DataTransfer.Contains(TilesFormat))
        {
            if (target is not { Named: true } to || _vm.SelectionProblem() != null) return;
            var count = _vm.SelectedCount;
            // A photo is easily pulled by mistake: said first, with where it would go.
            if (await Dialogs.ConfirmAsync(this, "Move",
                    $"Move {(count == 1 ? "the selected photo or video" : $"the {count:N0} selected photos and videos")} into {_vm.PlaceWords(to.Where)}?"))
                error = await _vm.MoveSelectionAsync(to.Where);
        }
        else if (e.DataTransfer.TryGetValue(BrowseDrag.Format) is { } drag)
        {
            // Copying many gigabytes into the wrong folder is easy to start and slow to undo: said first.
            if (target is { } t && await Dialogs.ConfirmAsync(this, drag.Cloud == null ? "Upload" : "Copy",
                    _vm.DropQuestion(drag.Entries.Select(x => (x.Name, x.IsFolder)).ToList(),
                        drag.Cloud is { } cloud ? $"{drag.Where} ({cloud.Name})" : drag.Where, t.Where)))
                error = await _vm.DropAsync(drag, t.Where);
        }
        else if (e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() is { Count: > 0 } paths)
        {
            // Onto a folder: asked, then it starts. Elsewhere: where it goes is asked first.
            if (target is { Named: true } named)
            {
                if (await Dialogs.ConfirmAsync(this, "Upload", _vm.DropQuestion(
                        paths.Select(x => (Path.GetFileName(x.TrimEnd('\\', '/')), Directory.Exists(x))).ToList(), "this computer", named.Where)))
                    error = await _vm.DropAsync(paths, named.Where);
            }
            else ShowOverlay(new CloudPutPanel(_vm.PutUpload(paths, target?.Where)));
        }
        if (error != null) await Dialogs.InfoAsync(this, "It did not start", error);
    }

    /// <summary>The bucket's originals to a folder; the downloads card above the photos says how far, and where they are.</summary>
    private async void OnExportBucket(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var start = _vm.Downloads.LastFolder is { } last && Directory.Exists(last)
            ? await StorageProvider.TryGetFolderFromPathAsync(last)
            : await StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Copy the bucket to", SuggestedStartLocation = start });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } target) return;
        try
        {
            _vm.ExportBucket(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.InfoAsync(this, "Copy the bucket", ex.Message);
        }
    }

    /// <summary>Download: the selected photos and videos to this computer.</summary>
    private async void OnDownloadSelection(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) await DownloadAsk.AskAsync(this, _vm.Downloads, _vm.SelectedItems());
    }

    /// <summary>Download on the Photo or Video tab: the one in the panel.</summary>
    private async void OnPanelDownload(object? sender, RoutedEventArgs e)
    {
        if (_vm?.PanelPlayer is { } player) await DownloadAsk.AskAsync(this, _vm.Downloads, [player.Current.Item]);
    }

    private void OnShowDownload(string path) => DownloadAsk.Show(this, path);
}
