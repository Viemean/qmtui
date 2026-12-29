using System.Collections.ObjectModel;
using System.Text;
using Rectangle = System.Drawing.Rectangle;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using QmTui.Api;
using QmTui.Models;
using QmTui.Player;
using QmTui.Services;
using QmTui.Services.AudioRecognition;
using QmTui.Utils;

namespace QmTui.UI;

/// <summary>
/// 主视窗：协调顶部搜索栏、左侧导航栏、中央歌曲列表、右侧歌词视窗与底部现代化控制栏
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly IPlayer _player;
    private readonly bool _isWebMode;
    private long _lastUserActivityTick = Environment.TickCount64;
    private object? _aodInactivityTimerToken;
    private object? _macEventPumpTimeoutToken;
    private readonly SystemMediaSessionService _mprisService;
    private PlaybackMode _currentPlaybackMode;
    private readonly TextField _searchField;
    private readonly FrameView _sidebarFrame;
    private readonly ListView _sidebarList;
    private readonly MiniCoverView _miniCoverView;
    private readonly SongListView _songListView;
    private readonly ListeningFootprintView _footprintView;
    private readonly FrameView _lyricFrame;
    private readonly ListView _lyricListView;
    private LyricListDataSource? _lyricDataSource;
    private readonly ThinScrollBarView _lyricScrollBar;
    private readonly ArtistAlbumDetailView _artistAlbumDetailView;
    private readonly SongCommentView _songCommentView;
    private bool _isCommentViewActive;
    private readonly PlayerControlBar _controlBar;
    private readonly View _footerBar;
    private readonly List<FooterActionButton> _footerButtons = [];
    private FooterActionButton? _loudnessButton;
    private readonly Label _sidebarTitleLabel;
    private readonly Label _songListTitleLabel;
    private readonly Label _lyricTitleLabel;
    private readonly Label _searchLabel;
    private SearchCategory _searchCategory = SearchCategory.Songs;
    private readonly Button _searchSongsBtn;
    private readonly Button _searchPlaylistsBtn;
    private readonly Button _searchAlbumsBtn;
    private readonly Button _searchUsersBtn;
    private readonly Dictionary<string, List<Song>> _cachedSearchSongs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Playlist>> _cachedSearchPlaylists = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Album>> _cachedSearchAlbums = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<UserSummary>> _cachedSearchUsers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Button _userStatusBtn;
    private readonly Button _recognizeBtn;
    private readonly Button _webBtn;
    private readonly Button _themeBtn;
    private readonly Button _helpBtn;
    private WebPlaybackServer? _standaloneWebServer;
    private string? _currentPlayUrl;
    private bool _isTuiAudioDisabled;
    private bool _isWebPlaying;
    private double _webVirtualPosition;
    private object? _webVirtualTickerToken;
    private readonly NowPlayingView _nowPlayingView;
    private bool _isNowPlayingViewActive;
    private readonly AodView _aodView;
    private bool _isAodMode;
    private bool _isSearchActive;
    private IRunnable? _activeModalDialog;
    internal IRunnable? ActiveModalDialog => _activeModalDialog;
    private readonly QuickSearchFloatingBar _quickSearchBar;
    private long _lastTransClickTicks;
    private long _lastMatchClickTicks;
    private readonly Label _lyricTransBtn;
    private readonly Label _lyricImmersiveBtn;
    private readonly Label _lyricMatchBtn;
    private readonly Label _listenTogetherStatusLabel;
    private bool _isImmersiveMode;
    private long _lastImmersiveActivityTick;
    private object? _immersiveActivityTimerToken;
    private bool _showTranslation = true;
    private bool _hasTranslation;

    private readonly List<LyricLine> _currentLyrics = [];
    private readonly List<int> _lyricItemToLineIndex = [];
    private readonly Dictionary<int, int> _lyricLineToFirstItemIndex = [];
    private int _lastLyricViewportWidth;
    private object? _lyricResizeTimerToken;
    private int _currentActiveLyricIndex = -1;
    private Song? _activeSong;
    private AudioQualityTier _preferredQualityTier;
    private AudioQualityTier _actualQualityTier;

    private string? _cachedFormattedLyricsPayload;
    private string? _cachedFormattedLyricsSongMid;
    private int _cachedFormattedLyricsCount = -1;

    private string? GetOrBuildFormattedLyricsPayload()
    {
        if (_currentLyrics.Count == 0) return null;
        var currentMid = _activeSong?.Mid ?? "";
        if (_cachedFormattedLyricsPayload != null &&
            _cachedFormattedLyricsSongMid == currentMid &&
            _cachedFormattedLyricsCount == _currentLyrics.Count)
        {
            return _cachedFormattedLyricsPayload;
        }

        var sb = new StringBuilder();
        foreach (var line in _currentLyrics)
        {
            var ts = line.Timestamp;
            var timeStr = $"[{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}]";
            sb.AppendLine($"{timeStr}{line.Text}");
            if (!string.IsNullOrWhiteSpace(line.Trans))
            {
                sb.AppendLine($"{timeStr}{line.Trans}");
            }
        }

        _cachedFormattedLyricsSongMid = currentMid;
        _cachedFormattedLyricsCount = _currentLyrics.Count;
        _cachedFormattedLyricsPayload = sb.ToString();
        return _cachedFormattedLyricsPayload;
    }

    private void InvalidateFormattedLyricsCache()
    {
        _cachedFormattedLyricsPayload = null;
        _cachedFormattedLyricsSongMid = null;
        _cachedFormattedLyricsCount = -1;
    }

    private string _lastSearchQuery = "";
    private int _searchCurrentPage = 1;
    private bool _hasMoreSearchResults;
    private int _searchPlaylistsCurrentPage = 1;
    private bool _hasMoreSearchPlaylists = true;
    private int _searchAlbumsCurrentPage = 1;
    private bool _hasMoreSearchAlbums = true;
    private bool _isLoadingMore;
    private bool _isSearching;
    private const int PageSize = 50;

    private Playlist? _currentDrilldownPlaylist;
    private List<Playlist> _cachedPlaylists = [];
    private bool _isViewingPlaylistsList;
    private int _isAddToPlaylistOpen;
    private readonly HashSet<string> _favoritePendingSongKeys = new();

    private Album? _currentDrilldownAlbum;
    private AlbumDetail? _currentAlbumDetail;
    private List<Album> _cachedAlbums = [];
    private bool _isViewingAlbumsList;

    private List<Playlist> _cachedUserPlaylists = [];
    private string _currentUserName = "";
    private ViewMode _playlistDrilldownOrigin = ViewMode.Other;
    private (long Value, List<Playlist> UserPlaylists, PublicPlaylistDetail? Playlist)? _cachedNumericSearchTarget;

    // 云端最近播放增量拉取的 updateTime 锚点（0 表示首次全量）
    // 云端增量锚点由 RecentPlayHistory 按账号持久化管理

    internal enum SearchCategory
    {
        Songs,
        Playlists,
        Albums,
        Users
    }

    private enum ViewMode
    {
        Search,
        Favorite,
        DailyRecommend,
        MillionRecommend,
        GuessRecommend,
        PlaylistDrilldown,
        PlaylistsList,
        UserPlaylists,
        FavoriteAlbums,
        AlbumDrilldown,
        ArtistDetail,
        AlbumDetail,
        RecentPlay,
        ListeningFootprint,
        LocalMusic,
        WebDav,
        Other
    }
    private ViewMode _currentViewMode = ViewMode.Other;

    // 猜你喜欢（个性电台流模式）服务实例
    private readonly RadioService _radioService = RadioService.Instance;
    private bool IsRadioModeActive => _radioService.IsCurrentSongInRadio(_activeSong) || _currentViewMode == ViewMode.GuessRecommend;

    // 终端窗口前后台焦点状态与 ANSI 1004 Focus Reporting 过滤状态机
    public static bool IsTerminalWindowFocused { get; private set; } = true;
    private long _lastEscRcvTick;
    private bool _sawBracketAfterEsc;
    private int _escSequenceCounter;

    private readonly HashSet<string> _favoriteSongMids = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<long> _favoriteSongIds = [];

    private int _currentFocusedWindowIndex = 1;
    private bool _sidebarClickInEmptyArea;
    private int _favoriteCurrentPage = 1;
    private int _favoriteTotalCount;
    private bool _hasMoreFavorites;
    private bool _isLoadingMoreFavorites;
    private const int FavoritePageSize = 100;

    private int _playlistCurrentPage = 1;
    private bool _hasMorePlaylistSongs;
    private bool _isLoadingMorePlaylistSongs;
    private const int PlaylistPageSize = 100;

    private int _preMuteVolume = 80;
    private int _webServerPort = 9999;
    private long _lastUserLyricScrollTick;
    private long _lastProgressSaveTick;

    public MainWindow(IPlayer player, bool isWebMode = false)
    {
        _player = player;
        _isWebMode = isWebMode;

        if (_player is WebPlayer webPlayer)
        {
            _standaloneWebServer = webPlayer.Server;
            _webServerPort = webPlayer.Port;
            AttachWebServerEvents(_standaloneWebServer);
        }

        // 载入持久化登录凭证并在后台自动补齐专属 musickey
        UserSession.Load();
        _preferredQualityTier = AudioQualityHelper.Parse(UserSession.Current.PreferredQuality);
        _actualQualityTier = _preferredQualityTier;
        _currentPlaybackMode = UserSession.Current.PlaybackMode;
        PlaybackQueueService.Instance.Mode = _currentPlaybackMode;
        int initialVolume = UserSession.Current.Volume > 0 ? UserSession.Current.Volume : 80;
        _preMuteVolume = initialVolume;
        _player.SetVolume(initialVolume);

        _mprisService = new SystemMediaSessionService();
        SetupMprisService();
        SetupConnectService();

        Task.Run(async () =>
        {
            var keyReady = await LoginService.EnsureMusicKeyAsync();
            var profileReady = UserSession.Current.IsLoggedIn &&
                               await MusicApi.RefreshCurrentUserProfileAsync();
            if (keyReady || profileReady)
            {
                Application.Invoke(UpdateTopRightButtonsLayout);
            }
        });

        Title = "";
        BorderStyle = LineStyle.None;
        X = 0;
        Y = 0;
        Width = Dim.Fill();
        Height = Dim.Fill();
        SetScheme(MikuTheme.Base);

        // 顶部搜索栏与用户信息
        _searchLabel = new Label
        {
            Text = "搜索:",
            X = 1,
            Y = 0
        };
        Add(_searchLabel);

        // 顶部用户状态按钮：通过点击或 U 快捷键唤起
        _userStatusBtn = new Button
        {
            Text = GetUserStatusText(),
            NoDecorations = true,
            Y = 0,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false
        };
        _userStatusBtn.TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop;
        _userStatusBtn.KeyBindings.Remove(Key.Space);
        _userStatusBtn.Accepting += (s, e) => ShowLoginDialog();
        Add(_userStatusBtn);

        // 顶部听歌识曲按钮：位于账号按钮左侧
        _recognizeBtn = new Button
        {
            Text = "[R] 识曲",
            NoDecorations = true,
            Y = 0,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false
        };
        _recognizeBtn.TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop;
        _recognizeBtn.KeyBindings.Remove(Key.Space);
        _recognizeBtn.Accepting += (s, e) => ShowAudioRecognitionDialog();
        Add(_recognizeBtn);

        // 顶部 Web 协同按钮：独立位于账号按钮右侧
        _webBtn = new Button
        {
            Text = "[W] Web",
            NoDecorations = true,
            Y = 0,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false
        };
        _webBtn.TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop;
        _webBtn.KeyBindings.Remove(Key.Space);
        _webBtn.Accepting += (s, e) => HandleWebButtonClicked();
        Add(_webBtn);

        // 顶部主题切换按钮：位于 Web 按钮右侧（循环切换：自动 -> 亮色 -> 暗色 -> 自动）
        _themeBtn = new Button
        {
            Text = GetThemeButtonText(),
            NoDecorations = true,
            Y = 0,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false
        };
        _themeBtn.TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop;
        _themeBtn.KeyBindings.Remove(Key.Space);
        _themeBtn.Accepting += (s, e) => HandleThemeButtonClicked();
        Add(_themeBtn);

        // 顶部帮助按钮：键位与鼠标操作总览（按 ? 或 F1 同样唤起）
        _helpBtn = new Button
        {
            NoDecorations = true,
            Y = 0,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false
        };
        _helpBtn.TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop;
        _helpBtn.KeyBindings.Remove(Key.Space);
        _helpBtn.Accepting += (s, e) => ShowHelpDialog();
        Add(_helpBtn);

        _searchField = new TextField
        {
            X = Pos.Right(_searchLabel) + 1,
            Y = 0,
            Width = Dim.Fill(36),
            Text = "",
            CanFocus = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _searchField.MouseEvent += (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked))
            {
                _searchField.CanFocus = true;
                _isSearchActive = true;
                _searchField.SetFocus();
            }
        };
        _searchField.EnableMiddleClickPaste(onFocused: () =>
        {
            _isSearchActive = true;
            Application.Invoke(UpdateFrameBorderHighlights);
        });

        _searchSongsBtn = new Button
        {
            Text = "[1单曲]",
            NoDecorations = true,
            X = Pos.Right(_searchField) + 1,
            Y = 0,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false,
            Visible = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _searchSongsBtn.KeyBindings.Remove(Key.Space);
        _searchSongsBtn.Accepting += async (s, e) => await OnContextAction1Async();
        Add(_searchSongsBtn);

        _searchPlaylistsBtn = new Button
        {
            Text = "[2歌单]",
            NoDecorations = true,
            X = Pos.Right(_searchSongsBtn) + 1,
            Y = 0,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false,
            Visible = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _searchPlaylistsBtn.KeyBindings.Remove(Key.Space);
        _searchPlaylistsBtn.Accepting += async (s, e) => await OnContextAction2Async();
        Add(_searchPlaylistsBtn);

        _searchAlbumsBtn = new Button
        {
            Text = "[3专辑]",
            NoDecorations = true,
            X = Pos.Right(_searchPlaylistsBtn) + 1,
            Y = 0,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false,
            Visible = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _searchAlbumsBtn.KeyBindings.Remove(Key.Space);
        _searchAlbumsBtn.Accepting += async (s, e) => await OnContextAction3Async();
        Add(_searchAlbumsBtn);

        _searchUsersBtn = new Button
        {
            Text = "[4用户]",
            NoDecorations = true,
            X = Pos.Right(_searchAlbumsBtn) + 1,
            Y = 0,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false,
            Visible = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _searchUsersBtn.KeyBindings.Remove(Key.Space);
        _searchUsersBtn.Accepting += async (s, e) => await OnContextAction4Async();
        Add(_searchUsersBtn);

        // 初始化顶部按钮的独立防重叠自适应布局
        UpdateTopRightButtonsLayout();
        _searchField.KeyDown += async (s, k) =>
        {
            if (k == Key.V.WithCtrl)
            {
                k.Handled = true;
                _searchField.PasteFromClipboard(preferPrimary: false);
                return;
            }
            if (k == Key.Enter)
            {
                k.Handled = true;
                _isSearchActive = false;
                _searchField.CanFocus = false;
                await ExecuteSearchAsync();
                _songListView?.SetFocusToList();
                Application.Invoke(UpdateFrameBorderHighlights);
            }
            else if (k == Key.Tab || k.ToString().Contains("Tab"))
            {
                k.Handled = true;
                _isSearchActive = false;
                _searchField.CanFocus = false;
                SwitchNextFocusWindow(!k.IsShift);
            }
            else if (k == Key.Esc || k == Key.CursorDown || k == Key.CursorUp)
            {
                k.Handled = true;
                _isSearchActive = false;
                _searchField.CanFocus = false;
                _songListView?.SetFocusToList();
                Application.Invoke(UpdateFrameBorderHighlights);
            }
        };
        Add(_searchField);

        // 左侧导航栏（固定 14 宽）
        _sidebarFrame = new FrameView
        {
            Title = "",
            X = 0,
            Y = 1,
            Width = 14,
            Height = 13,
            CanFocus = true,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _sidebarFrame.SetScheme(MikuTheme.FrameBorderActive);
        _sidebarList = new ListView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill()
        };
        _sidebarList.KeyBindings.Remove(Key.Space);
        _sidebarList.KeyDown += (s, k) =>
        {
            if (k == Key.Tab || k.ToString().Contains("Tab"))
            {
                k.Handled = true;
                SwitchNextFocusWindow(!k.IsShift);
                return;
            }
            if (k == Key.CursorRight)
            {
                k.Handled = true;
                SetFocusToWindow(1);
            }
        };
        _sidebarList.MouseEvent += (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked) || m.Flags.HasFlag(MouseFlags.LeftButtonPressed))
            {
                SetFocusToWindow(0);
            }
            // 拦截对列表项下方空白区域的双击与多余点击，避免错误激活或重入当前选中选项
            bool inEmpty = m.Position.HasValue && m.Position.Value.Y >= (_sidebarList.Source?.Count ?? 0);
            if (inEmpty)
            {
                _sidebarClickInEmptyArea = true;
                if (m.Flags.HasFlag(MouseFlags.LeftButtonDoubleClicked) || m.Flags.HasFlag(MouseFlags.LeftButtonClicked))
                {
                    m.Handled = true;
                }
            }
            else
            {
                _sidebarClickInEmptyArea = false;
            }
        };
        _sidebarList.SetSource(new ObservableCollection<string>
        {
            "搜索结果",
            "我的喜欢",
            "每日30首",
            "百万收藏",
            "猜你喜欢",
            "我的歌单",
            "收藏专辑",
            "最近播放",
            "听歌足迹",
            "本地音乐",
            "WebDAV",
            "远程控制"
        });
        _sidebarFrame.Add(_sidebarList);
        _sidebarFrame.MouseEvent += (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked) || m.Flags.HasFlag(MouseFlags.LeftButtonPressed))
            {
                SetFocusToWindow(0);
            }
            if (m.Flags.HasFlag(MouseFlags.LeftButtonDoubleClicked))
            {
                m.Handled = true;
            }
        };
        Add(_sidebarFrame);

        // 1 左侧下半部分常驻直角正方形迷你封面视窗
        _miniCoverView = new MiniCoverView
        {
            X = 0,
            Y = Pos.Bottom(_sidebarFrame),
            Width = 14,
            Height = 8
        };
        _miniCoverView.CoverClicked += ToggleNowPlayingView;
        Add(_miniCoverView);

        // 中央歌曲列表视窗（解耦封装）
        _songListView = new SongListView
        {
            X = Pos.Right(_sidebarFrame),
            Y = 1
        };
        _songListView.Clicked += () => SetFocusToWindow(1);
        _songListView.SongAccepted += async song =>
        {
            if (_currentViewMode != ViewMode.GuessRecommend && _songListView.Songs.Count > 0)
            {
                int curIdx = _songListView.SelectedItem ?? 0;
                if (curIdx < 0 || curIdx >= _songListView.Songs.Count)
                {
                    curIdx = _songListView.Songs.ToList().FindIndex(s => s.Mid == song.Mid);
                    if (curIdx < 0) curIdx = 0;
                }
                PlaybackSourceContext? sourceContext = null;
                if (_currentViewMode == ViewMode.PlaylistDrilldown && _currentDrilldownPlaylist != null)
                {
                    var p = _currentDrilldownPlaylist;
                    if (!p.IsMyFavorite && p.DirId != 201 && p.DirId != 211111)
                    {
                        string pId = p.Tid > 0 ? p.Tid.ToString() : p.DirId.ToString();
                        if (!string.IsNullOrEmpty(pId) && pId != "0")
                        {
                            sourceContext = new PlaybackSourceContext.Playlist(pId, p.Title);
                        }
                    }
                }
                else if (_currentViewMode == ViewMode.AlbumDrilldown && _currentDrilldownAlbum != null)
                {
                    var a = _currentDrilldownAlbum;
                    sourceContext = new PlaybackSourceContext.Album(a.Mid, a.Id, a.Title);
                }
                else if (_currentViewMode == ViewMode.AlbumDetail && _currentAlbumDetail != null)
                {
                    var a = _currentAlbumDetail;
                    sourceContext = new PlaybackSourceContext.Album(a.Mid, a.Id, a.Name);
                }

                PlaybackQueueService.Instance.Mode = _currentPlaybackMode;
                PlaybackQueueService.Instance.SetQueue(_songListView.Songs, curIdx, sourceContext);
            }
            await PlaySongAsync(song);
        };
        _songListView.SongPlayNextRequested += song =>
        {
            PlaybackQueueService.Instance.InsertNext(song);
            _controlBar?.UpdateStatus($"下一首将播放: {song.Title} - {song.Artist}");
        };
        _songListView.TabNavigationRequested += forward => SwitchNextFocusWindow(forward);
        _songListView.LoadMoreRequested += async () =>
        {
            if (_currentViewMode == ViewMode.Search)
            {
                await LoadMoreSearchResultsAsync();
            }
            else if (_currentViewMode == ViewMode.Favorite)
            {
                await LoadMoreFavoriteSongsAsync();
            }
            else if (_currentViewMode == ViewMode.PlaylistDrilldown)
            {
                await LoadMorePlaylistSongsAsync();
            }
            else if (_currentViewMode == ViewMode.ArtistDetail)
            {
                if (_singerSubMode == SingerSubMode.Songs)
                {
                    await LoadMoreSingerSongsAsync();
                }
                else if (_singerSubMode == SingerSubMode.Albums)
                {
                    await LoadMoreSingerAlbumsAsync();
                }
            }
        };
        Add(_songListView);

        _footprintView = new ListeningFootprintView
        {
            X = Pos.Right(_sidebarFrame),
            Y = 1,
            Width = Dim.Percent(58),
            Height = Dim.Fill(5),
            Visible = false
        };
        _footprintView.SongAccepted += async song =>
        {
            await PlaySongAsync(song);
        };
        _footprintView.PlayQueueAccepted += async (songs, curIdx) =>
        {
            if (songs.Count > 0 && curIdx >= 0 && curIdx < songs.Count)
            {
                PlaybackQueueService.Instance.Mode = _currentPlaybackMode;
                PlaybackQueueService.Instance.SetQueue(songs, curIdx);
                await PlaySongAsync(songs[curIdx]);
            }
        };
        _footprintView.TabNavigationRequested += forward => SwitchNextFocusWindow(forward);
        Add(_footprintView);

        // 主列表即时查找悬浮窗 (G 键触发) - 置于中央歌曲列表视窗内靠上居中，避免与右侧分割线重叠
        _quickSearchBar = new QuickSearchFloatingBar
        {
            X = Pos.Center(),
            Y = 1
        };
        _quickSearchBar.SearchProvider = kw => _songListView.PerformInListSearch(kw);
        _quickSearchBar.RowSelected += rowIdx => _songListView.ScrollToAndSelectItem(rowIdx);
        _quickSearchBar.DismissRequested += () =>
        {
            _songListView.ClearSearchHighlights();
            _songListView.SetFocusToList();
        };
        _songListView.Add(_quickSearchBar);

        _sidebarList.Accepted += async (s, e) =>
        {
            if (_sidebarClickInEmptyArea)
            {
                _sidebarClickInEmptyArea = false;
                return;
            }
            CancelFavoriteSync();
            ClearNavigationStack();
            var idx = _sidebarList.SelectedItem ?? 0;
            if (idx != 8)
            {
                _footprintView.Visible = false;
                _songListView.Visible = true;
            }
            if (idx == 0)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                await ExecuteSearchAsync();
            }
            else if (idx == 1)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                await LoadFavoriteSongsAsync();
            }
            else if (idx == 2)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                await LoadDailyRecommendSongsAsync();
            }
            else if (idx == 3)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                await LoadMillionRecommendSongsAsync();
            }
            else if (idx == 4)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                await ResumeOrStartGuessRadioAsync();
            }
            else if (idx == 5)
            {
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                await LoadPlaylistsAsync();
            }
            else if (idx == 6)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                await LoadFavoriteAlbumsAsync();
            }
            else if (idx == 7)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                _footprintView.Visible = false;
                _songListView.Visible = true;
                await LoadRecentPlaySongsAsync();
            }
            else if (idx == 8)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                await LoadListeningFootprintAsync();
            }
            else if (idx == 9)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                _footprintView.Visible = false;
                _songListView.Visible = true;
                await LoadLocalMusicAsync();
            }
            else if (idx == 10)
            {
                _isViewingPlaylistsList = false;
                _currentDrilldownPlaylist = null;
                _isViewingAlbumsList = false;
                _currentDrilldownAlbum = null;
                _footprintView.Visible = false;
                _songListView.Visible = true;
                await LoadWebDavMusicAsync();
            }
            else if (idx == 11)
            {
                ShowConnectDialog();
            }
            if (_currentViewMode == ViewMode.ListeningFootprint && _footprintView.Visible)
            {
                _footprintView.SetFocusToList();
            }
            else
            {
                _songListView.SetFocusToList();
            }
            Application.Invoke(UpdateFrameBorderHighlights);
        };

        // 右侧实时歌词视窗（标题由冗长文案简化为“歌词”）
        _lyricFrame = new FrameView
        {
            Title = "",
            X = Pos.Right(_songListView),
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(5),
            CanFocus = true,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _lyricFrame.SetScheme(MikuTheme.FrameBorderActive);
        _lyricListView = new ListView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill()
        };
        _lyricListView.KeyBindings.Remove(Key.Space);
        _lyricListView.SetSource(new ObservableCollection<string> { "暂无歌词" });
        _lyricListView.ViewportChanged += (s, e) =>
        {
            int curW = _lyricListView.Viewport.Width;
            if (curW > 0 && curW != _lastLyricViewportWidth)
            {
                _lastLyricViewportWidth = curW;
                if (_lyricResizeTimerToken != null)
                {
                    Application.RemoveTimeout(_lyricResizeTimerToken);
                    _lyricResizeTimerToken = null;
                }
                _lyricResizeTimerToken = Application.AddTimeout(TimeSpan.FromMilliseconds(150), () =>
                {
                    _lyricResizeTimerToken = null;
                    RefreshLyricListView();
                    return false;
                });
            }
        };
        _lyricListView.RowRender += (s, e) =>
        {
            if (_currentActiveLyricIndex >= 0 && e.Row >= 0 && e.Row < _lyricItemToLineIndex.Count)
            {
                int lineIdx = _lyricItemToLineIndex[e.Row];
                if (lineIdx == _currentActiveLyricIndex)
                {
                    // 当前播放句：高亮显示
                    e.RowAttribute = new Terminal.Gui.Drawing.Attribute(MikuTheme.QqGreenPrimary, Color.None);
                    return;
                }
            }

            // 未播放行与空行样式
            e.RowAttribute = new Terminal.Gui.Drawing.Attribute(MikuTheme.QqTextLyricDim, Color.None);
        };
        bool isLyricMouseInButtonArea = false;
        _lyricListView.MouseEvent += (s, m) =>
        {
            int frameW = _lyricFrame.Viewport.Width;
            int frameH = _lyricFrame.Viewport.Height;
            if (frameW > 0 && frameH > 0 && m.Position is { } pos && pos.X >= frameW - 18 && pos.Y >= frameH - 3)
            {
                isLyricMouseInButtonArea = true;
                m.Handled = true;
                return;
            }
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked) || m.Flags.HasFlag(MouseFlags.LeftButtonPressed))
            {
                isLyricMouseInButtonArea = false;
            }
            if (m.Flags.HasFlag(MouseFlags.WheeledUp) || m.Flags.HasFlag(MouseFlags.WheeledDown) ||
                m.Flags.HasFlag(MouseFlags.LeftButtonClicked) || m.Flags.HasFlag(MouseFlags.LeftButtonPressed))
            {
                _lastUserLyricScrollTick = Environment.TickCount64;
                SetFocusToWindow(2);
            }
        };
        _lyricFrame.MouseEvent += (s, m) =>
        {
            int frameW = _lyricFrame.Viewport.Width;
            int frameH = _lyricFrame.Viewport.Height;
            if (frameW > 0 && frameH > 0 && m.Position is { } pos && pos.X >= frameW - 18 && pos.Y >= frameH - 3)
            {
                isLyricMouseInButtonArea = true;
                m.Handled = true;
                return;
            }
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked) || m.Flags.HasFlag(MouseFlags.LeftButtonPressed))
            {
                isLyricMouseInButtonArea = false;
            }
            if (m.Flags.HasFlag(MouseFlags.WheeledUp) || m.Flags.HasFlag(MouseFlags.WheeledDown) ||
                m.Flags.HasFlag(MouseFlags.LeftButtonClicked) || m.Flags.HasFlag(MouseFlags.LeftButtonPressed))
            {
                _lastUserLyricScrollTick = Environment.TickCount64;
                SetFocusToWindow(2);
            }
        };
        _lyricListView.KeyDown += (s, k) =>
        {
            if (k == Key.Tab || k.ToString().Contains("Tab"))
            {
                k.Handled = true;
                SwitchNextFocusWindow(!k.IsShift);
                return;
            }
            if (k == Key.CursorLeft)
            {
                k.Handled = true;
                _songListView.SetFocusToList();
                return;
            }
            if (k == Key.CursorUp || k == Key.CursorDown || k == Key.PageUp || k == Key.PageDown || k == Key.Home || k == Key.End)
            {
                _lastUserLyricScrollTick = Environment.TickCount64;
            }
        };
        _lyricListView.Accepted += async (s, e) =>
        {
            if (isLyricMouseInButtonArea) return;
            _lastUserLyricScrollTick = 0;
            var idx = _lyricListView.SelectedItem ?? -1;
            if (idx >= 0 && idx < _lyricItemToLineIndex.Count && _activeSong != null)
            {
                var lyricIdx = _lyricItemToLineIndex[idx];
                if (lyricIdx >= 0 && lyricIdx < _currentLyrics.Count)
                {
                    var targetSec = _currentLyrics[lyricIdx].Timestamp.TotalSeconds;
                    await _player.SeekAsync(targetSec);
                    Application.Invoke(() =>
                    {
                        UpdateProgress(targetSec);
                    });
                }
            }
        };
        _lyricFrame.Add(_lyricListView);

        _lyricScrollBar = new ThinScrollBarView
        {
            X = Pos.AnchorEnd(1),
            Y = 0,
            Height = Dim.Fill(),
            AutoShowOnMetricsChange = false
        };
        _lyricScrollBar.ScrollPositionChanged += targetRow =>
        {
            int sourceCount = _lyricListView.Source?.Count ?? 0;
            if (sourceCount > 0)
            {
                int clamped = Math.Clamp(targetRow, 0, sourceCount - 1);
                _lyricListView.SelectedItem = clamped;
                _lyricListView.Viewport = new Rectangle(_lyricListView.Viewport.X, clamped, _lyricListView.Viewport.Width, _lyricListView.Viewport.Height);
                _lastUserLyricScrollTick = Environment.TickCount64;
            }
        };
        _lyricFrame.Add(_lyricScrollBar);

        // 歌词界面右下角按钮排布（严格物理对齐）：
        // 上行：            [Y] 匹配
        // 下行：[T]译    [P] 全屏
        _lyricTransBtn = new Label
        {
            Text = "[T]译",
            X = Pos.AnchorEnd(16),
            Y = Pos.AnchorEnd(1),
            Width = 5,
            Height = 1,
            Visible = false,
            CanFocus = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop,
            HotKeySpecifier = (Rune)0
        };
        _lyricTransBtn.MouseEvent += (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked))
            {
                var now = Environment.TickCount64;
                if (now - _lastTransClickTicks > 200 && _hasTranslation)
                {
                    _lastTransClickTicks = now;
                    ToggleTranslation();
                }
                m.Handled = true;
            }
        };

        _lyricImmersiveBtn = new Label
        {
            Text = "[P] 全屏",
            X = Pos.AnchorEnd(9),
            Y = Pos.AnchorEnd(1),
            Width = 8,
            Height = 1,
            CanFocus = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop,
            HotKeySpecifier = (Rune)0
        };
        _lyricImmersiveBtn.MouseEvent += (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked))
            {
                ToggleImmersiveMode();
                m.Handled = true;
            }
        };

        _lyricMatchBtn = new Label
        {
            Text = "[Y] 匹配",
            X = Pos.AnchorEnd(9),
            Y = Pos.AnchorEnd(2),
            Width = 8,
            Height = 1,
            CanFocus = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop,
            HotKeySpecifier = (Rune)0,
            Visible = false
        };
        _lyricMatchBtn.MouseEvent += async (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked))
            {
                var now = Environment.TickCount64;
                if (now - _lastMatchClickTicks > 300)
                {
                    _lastMatchClickTicks = now;
                    await MatchOrRestoreLyricAsync();
                }
                m.Handled = true;
            }
        };

        _lyricFrame.Add(_lyricTransBtn, _lyricImmersiveBtn, _lyricMatchBtn);
        UpdateTranslationButtonHighlight();
        UpdateImmersiveButtonHighlight();
        UpdateLyricMatchButtonHighlight();

        _artistAlbumDetailView = new ArtistAlbumDetailView
        {
            Visible = false
        };
        _artistAlbumDetailView.Clicked += () => SetFocusToWindow(2);
        _artistAlbumDetailView.TabNavigationRequested += forward => SwitchNextFocusWindow(forward);
        _lyricFrame.Add(_artistAlbumDetailView);

        _songCommentView = new SongCommentView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            Visible = false,
            CanFocus = true
        };
        _songCommentView.CloseRequested += () => ToggleCommentView();
        _songCommentView.TabNavigationRequested += forward => SwitchNextFocusWindow(forward);
        _songCommentView.TotalCommentCountChanged += count =>
        {
            Application.Invoke(() =>
            {
                if (_isCommentViewActive)
                {
                    UpdateCommentTitle();
                }
            });
        };
        _lyricFrame.Add(_songCommentView);

        Add(_lyricFrame);

        _controlBar = new PlayerControlBar();
        _controlBar.CanFocus = true;
        _controlBar.TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop;
        _controlBar.Clicked += () => SetFocusToWindow(3);
        _controlBar.TabNavigationRequested += forward => SwitchNextFocusWindow(forward);
        _controlBar.PrevClicked += async () =>
        {
            if (!IsRadioModeActive)
            {
                await PlayPrevInCurrentListAsync();
            }
            else
            {
                _controlBar.UpdateStatus("[电台模式] 电台模式不支持上一首");
            }
        };
        _controlBar.PlayPauseClicked += async () =>
        {
            await TogglePlayOrPauseAsync();
        };
        _controlBar.NextClicked += async () =>
        {
            if (IsRadioModeActive)
            {
                await PlayNextRadioTrackAsync();
            }
            else
            {
                await PlayNextInCurrentListAsync();
            }
        };
        _controlBar.QualityClicked += ShowQualityDialog;
        _controlBar.DownloadClicked += ShowDownloadDialog;
        _controlBar.ModeClicked += TogglePlaybackMode;
        _controlBar.ShareClicked += HandleShareCurrentSong;
        _controlBar.UpdatePlaybackMode(_currentPlaybackMode);
        _controlBar.VolumeAdjustRequested += AdjustVolume;
        _controlBar.VolumeMuteToggled += ToggleMute;
        _controlBar.ExitRequested += () =>
        {
            _songListView.SetFocusToList();
            Application.Invoke(UpdateFrameBorderHighlights);
        };
        _songListView.ArtistClicked += (s) => OnArtistClicked(s);
        _songListView.AlbumClicked += (s) => OnAlbumClicked(s);
        _controlBar.SeekRequested += async (ratio) =>
        {
            double totalSec = _player.TotalDurationSeconds > 0
                ? _player.TotalDurationSeconds
                : (_activeSong?.Duration > 0 ? _activeSong.Duration : (_standaloneWebServer?.TotalDurationSeconds ?? 0));

            if (totalSec > 0)
            {
                var targetSec = Math.Clamp(ratio * totalSec, 0, totalSec);
                await SeekPlaybackPositionAsync(targetSec);
            }
        };
        _controlBar.UpdateVolume(initialVolume, initialVolume == 0);
        _controlBar.FavoriteClicked += async () =>
        {
            var targetSong = _activeSong ?? _songListView.GetSelectedSong();
            if (targetSong == null)
            {
                _controlBar.UpdateStatus("[操作提示] 当前暂无播放曲目，请先选择歌曲或点播");
                return;
            }
            if (targetSong.IsLocal || targetSong.IsWebDav)
            {
                _controlBar.UpdateStatus("本地/WebDAV 曲目不支持在线收藏");
                return;
            }
            await ToggleSongFavoriteAsync(targetSong);
        };
        _controlBar.AddToPlaylistClicked += async () =>
        {
            await HandleAddToPlaylistAsync();
        };
        Add(_controlBar);

        // 底部快捷按键操作栏（纯鼠标交互，悬停高亮，不污染键盘 Tab 流转）
        _footerBar = new View
        {
            X = 0,
            Y = Pos.AnchorEnd(1),
            Width = Dim.Fill(),
            Height = 1,
            CanFocus = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _footerBar.SetScheme(new Scheme
        {
            Normal = new Terminal.Gui.Drawing.Attribute(MikuTheme.MikuTextMuted, MikuTheme.MikuBgSurface)
        });

        var btnV = new FooterActionButton(" [V]播放界面", " [V]界面", ToggleNowPlayingView);
        var btnK = new FooterActionButton("[K]一起听", "[K]一起听", ShowListenTogetherDialog);
        var btnB = new FooterActionButton("[B]通知", "[B]通知", ToggleDesktopNotification);
        var btnM = new FooterActionButton("[M]静音", "[M]静音", ToggleMute);
        var btnVol = new FooterActionButton("[- / +]音量", "[-/+]音量", (flags) =>
        {
            if (flags.HasFlag(MouseFlags.WheeledUp))
            {
                AdjustVolume(5);
            }
            else if (flags.HasFlag(MouseFlags.WheeledDown))
            {
                AdjustVolume(-5);
            }
            else if (flags.HasFlag(MouseFlags.LeftButtonClicked) || flags.HasFlag(MouseFlags.RightButtonClicked))
            {
                _controlBar?.UpdateStatus("请使用滚轮切换音量");
            }
        });
        var btnSearch = new FooterActionButton("[/]搜索", "[/]搜索", () =>
        {
            if (_isNowPlayingViewActive) return;
            _searchField.CanFocus = true;
            _isSearchActive = true;
            _searchField.SetFocus();
        });
        var btnNext = new FooterActionButton("[N]下一首", "[N]下一首", () =>
        {
            if (_isNowPlayingViewActive || _currentViewMode == ViewMode.GuessRecommend || _songListView.Songs.Count == 0) return;
            int curIdx = _songListView.SelectedItem ?? -1;
            if (curIdx >= 0 && curIdx < _songListView.Songs.Count)
            {
                var song = _songListView.Songs[curIdx];
                PlaybackQueueService.Instance.InsertNext(song);
                _controlBar?.UpdateStatus($"下一首将播放: {song.Title} - {song.Artist}");
            }
        });
        var btnQueue = new FooterActionButton("[E]队列", "[E]队列", () =>
        {
            if (_isNowPlayingViewActive) return;
            ShowQueueDrawerDialog();
        });
        var btnFind = new FooterActionButton("[G]查找", "[G]查找", () =>
        {
            if (_isNowPlayingViewActive) return;
            ToggleQuickSearch();
        });
        var btnComment = new FooterActionButton("[C]评论", "[C]评论", () =>
        {
            if (_isNowPlayingViewActive && _nowPlayingView != null)
            {
                if (_nowPlayingView.CommentView.IsImagePreviewActive)
                {
                    _nowPlayingView.CommentView.CloseCommentImagePreview();
                    return;
                }
                if (!_nowPlayingView.IsCommentViewActive && (_activeSong == null || _activeSong.IsLocal || _activeSong.IsWebDav || _activeSong.IsPureLocalOrWebDav))
                {
                    _controlBar.UpdateStatus("[评论] 当前不是在线音乐，无法查看评论");
                    return;
                }
                _nowPlayingView.ToggleCommentView();
                return;
            }

            if (!_isCommentViewActive && (_activeSong == null || _activeSong.IsLocal || _activeSong.IsWebDav || _activeSong.IsPureLocalOrWebDav))
            {
                _controlBar.UpdateStatus("[评论] 当前不是在线音乐，无法查看评论");
                return;
            }

            ToggleCommentView();
        });

        bool loudnessOn = UserConfig.Current.EnableLoudnessNormalization;
        _loudnessButton = new FooterActionButton(
            loudnessOn ? "[X]响度均衡:开" : "[X]响度均衡:关",
            loudnessOn ? "[X]响度:开" : "[X]响度:关",
            ToggleLoudnessNormalization);

        _footerButtons.AddRange([btnV, btnK, btnB, btnM, btnVol, btnSearch, btnNext, btnQueue, btnFind, btnComment, _loudnessButton]);
        foreach (var btn in _footerButtons)
        {
            _footerBar.Add(btn);
        }
        Add(_footerBar);

        _listenTogetherStatusLabel = new Label
        {
            Text = "",
            X = Pos.AnchorEnd(18),
            Y = Pos.AnchorEnd(1),
            Width = 18,
            Height = 1,
            CanFocus = false,
            Visible = false
        };
        _listenTogetherStatusLabel.SetScheme(new Scheme
        {
            Normal = new Terminal.Gui.Drawing.Attribute(MikuTheme.QqGreenPrimary, MikuTheme.MikuBgSurface)
        });
        _listenTogetherStatusLabel.MouseEvent += (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked))
            {
                ShowListenTogetherDialog();
                m.Handled = true;
            }
        };
        Add(_listenTogetherStatusLabel);

        // 顶部三大窗格置顶常驻高亮标题
        _sidebarTitleLabel = new Label
        {
            Text = " 导航 ",
            X = 1,
            Y = 1,
            CanFocus = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _sidebarTitleLabel.SetScheme(MikuTheme.TitleHighlight);
        _sidebarTitleLabel.MouseEvent += (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked))
            {
                SetFocusToWindow(0);
                m.Handled = true;
            }
        };

        _songListTitleLabel = new Label
        {
            Text = " 歌曲列表 (就绪) ",
            X = Pos.Right(_sidebarFrame) + 1,
            Y = 1,
            CanFocus = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _songListTitleLabel.SetScheme(MikuTheme.TitleHighlight);
        _songListTitleLabel.MouseEvent += (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked))
            {
                SetFocusToWindow(1);
                m.Handled = true;
            }
        };
        _songListView.DisplayTitleChanged += title =>
        {
            Application.Invoke(() =>
            {
                _songListTitleLabel.Text = $" {title} ";
                _songListTitleLabel.SetNeedsDraw();
            });
        };

        _lyricTitleLabel = new Label
        {
            Text = " 歌词 ",
            X = Pos.Right(_songListView) + 1,
            Y = 1,
            CanFocus = false,
            TabStop = Terminal.Gui.ViewBase.TabBehavior.NoStop
        };
        _lyricTitleLabel.SetScheme(MikuTheme.TitleHighlight);
        long lastToggleCommentTick = 0;
        _lyricTitleLabel.MouseEvent += (s, m) =>
        {
            if (m.Flags.HasFlag(MouseFlags.LeftButtonClicked))
            {
                long now = Environment.TickCount64;
                if (now - lastToggleCommentTick > 300)
                {
                    lastToggleCommentTick = now;
                    ToggleCommentView();
                }
                m.Handled = true;
            }
        };

        Add(_sidebarTitleLabel);
        Add(_songListTitleLabel);
        Add(_lyricTitleLabel);

        _songListView.StatusNotification += msg => _controlBar.UpdateStatus(msg);

        // 全屏播放界面视图与控制栏联动
        _nowPlayingView = new NowPlayingView();
        _nowPlayingView.StatusNotification += msg => _controlBar.UpdateStatus(msg);
        _nowPlayingView.BackRequested += CloseNowPlayingView;
        _nowPlayingView.SeekRequested += async (time) =>
        {
            await SeekPlaybackPositionAsync(time.TotalSeconds);
        };
        _nowPlayingView.ToggleTranslationRequested += ToggleTranslation;
        _nowPlayingView.ToggleImmersiveRequested += ToggleImmersiveMode;
        _nowPlayingView.ArtistDrilldownRequested += HandleNowPlayingArtistClicked;
        _nowPlayingView.AlbumDrilldownRequested += (song) =>
        {
            CloseNowPlayingView();
            OnAlbumClicked(song);
        };
        _nowPlayingView.FocusControlBarRequested += () =>
        {
            SetFocusToWindow(3);
        };
        _nowPlayingView.FocusChangedNotification += () =>
        {
            Application.Invoke(UpdateFrameBorderHighlights);
        };
        _nowPlayingView.ShowQueueRequested += ShowQueueDrawerDialog;
        _nowPlayingView.MatchLyricRequested += async () => await MatchOrRestoreLyricAsync();
        _nowPlayingView.LoginRequested += ShowLoginDialog;
        _nowPlayingView.AddToPlaylistRequested += () => _ = HandleAddToPlaylistAsync();
        _nowPlayingView.FavoriteRequested += () => _ = HandleSmartFavoriteAsync();
        _nowPlayingView.ListenTogetherRequested += ShowListenTogetherDialog;
        _nowPlayingView.CommentViewToggled += active =>
        {
            if (_isCommentViewActive != active)
            {
                SetCommentViewState(active);
            }
        };
        Add(_nowPlayingView);
        _aodView = new AodView
        {
            Visible = false
        };
        Add(_aodView);
        if (_isWebMode)
        {
            if (_player is WebPlayer wp)
            {
                _controlBar.UpdateStatus($"Web播放已就绪: {wp.Url}");
            }
        }
        _controlBar.NowPlayingClicked += ToggleNowPlayingView;

        // 窗口整体尺寸改变时同步更新全屏播放界面的封面或详情页写真
        ViewportChanged += (s, e) =>
        {
            UpdateSidebarLayout();
            UpdateFooterLayout();
            if (_isNowPlayingViewActive)
            {
                _nowPlayingView.OnWindowResized();
            }
            else
            {
                if (_artistAlbumDetailView.Visible)
                {
                    _artistAlbumDetailView.OnWindowResized();
                }
                if (_miniCoverView.Visible)
                {
                    _miniCoverView.OnWindowResized();
                }
            }
        };

        // 鼠标活动唤醒全屏模式下自动隐藏的图标与刷新无操作看门狗
        MouseEvent += (s, m) =>
        {
            IsTerminalWindowFocused = true;
            _lastUserActivityTick = Environment.TickCount64;
            TriggerImmersiveActivity();
        };

        // 全局顶层按键预捕获，除搜索框文字输入外，统一拦截分发全局播放与视图快捷键
        Application.KeyDown += async (s, k) => await HandleGlobalKeyDownAsync(k);

        // 绑定播放器回调
        long lastModalPositionTick = 0;
        _player.PositionUpdated += pos =>
        {
            if (Application.TopRunnableView != null && !(Application.TopRunnableView is MainWindow))
            {
                long now = Environment.TickCount64;
                if (now - lastModalPositionTick < 1000)
                {
                    return;
                }
                lastModalPositionTick = now;
            }

            Application.Invoke(() =>
            {
                UpdateProgress(pos);
                UpdateLyrics(pos);
            });
        };

        _player.PlaybackFinished += () =>
        {
            Application.Invoke(async () =>
            {
                if (IsRadioModeActive)
                {
                    // 电台模式：单曲播放结束后自动切换至下一首
                    await PlayNextRadioTrackAsync();
                    return;
                }

                if ((PlaybackQueueService.Instance.ActiveSongs.Count > 0 || _songListView.Songs.Count > 0) && _activeSong != null)
                {
                    if (_currentPlaybackMode == PlaybackMode.SingleLoop)
                    {
                        // 单曲循环：原地重新播放该曲
                        await PlaySongAsync(_activeSong, 0);
                        return;
                    }

                    await PlayNextInCurrentListAsync(isAutoPlayback: true);
                }
            });
        };

        // 递归解除全部子控件对 Space 和 Tab 的默认拦截（TextField 除外），使全局快捷键与视窗可响应 Space 和 Tab
        UnbindSpaceKey(this);
        UnbindTabKeys(this);

        // 递归应用 Miku 现代色彩调色板至所有容器与组件
        MikuTheme.ApplyTo(this, MikuTheme.Base);
        _songListView.ApplyInnerScheme(MikuTheme.Base);
        _sidebarList.SetScheme(MikuTheme.Base);
        _lyricListView.SetScheme(MikuTheme.Lyric);
        MikuTheme.ApplyTo(_controlBar, MikuTheme.PlayerBar);
        _artistAlbumDetailView.ApplyInnerScheme();
        foreach (var btn in _footerButtons)
        {
            btn.UpdateScheme();
        }

        // 统一监听各视窗焦点变化，动态高亮获焦激活面板的边框
        _sidebarList.HasFocusChanged += (s, e) => Application.Invoke(UpdateFrameBorderHighlights);
        _songListView.HasFocusChanged += (s, e) => Application.Invoke(UpdateFrameBorderHighlights);
        _songListView.InnerFocusChanged += (s, e) => Application.Invoke(UpdateFrameBorderHighlights);
        _lyricListView.HasFocusChanged += (s, e) => Application.Invoke(UpdateFrameBorderHighlights);
        _artistAlbumDetailView.HasFocusChanged += (s, e) => Application.Invoke(UpdateFrameBorderHighlights);
        _controlBar.HasFocusChanged += (s, e) => Application.Invoke(UpdateFrameBorderHighlights);
        _searchField.HasFocusChanged += (s, e) =>
        {
            if (!_searchField.HasFocus)
            {
                _isSearchActive = false;
                _searchField.CanFocus = false;
            }
            Application.Invoke(UpdateFrameBorderHighlights);
        };

        UpdateFrameBorderHighlights();

        Application.AddTimeout(TimeSpan.FromMilliseconds(50), () =>
        {
            _isSearchActive = false;
            _searchField.CanFocus = false;
            SetFocusToWindow(0);
            UpdateFrameBorderHighlights();
            if (!UserSession.Current.IsLoggedIn)
            {
                ShowLoginDialog();
            }
            return false;
        });
        SetFocusToWindow(0);
        AudioPreRollManager.EnsureStarted();
        StartStreamAuditLoop();

        // 后台预热收藏曲目 ID 缓存，用于更新收藏状态
        if (UserSession.Current.IsLoggedIn)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var favRes = await MusicApi.GetFavoriteSongsAsync(1, 200);
                    lock (_favoriteSongMids)
                    {
                        foreach (var s in favRes.Songs)
                        {
                            if (!string.IsNullOrEmpty(s.Mid)) _favoriteSongMids.Add(s.Mid);
                            if (s.Id > 0) _favoriteSongIds.Add(s.Id);
                        }
                    }
                    if (_activeSong != null)
                    {
                        var isFav = (!string.IsNullOrEmpty(_activeSong.Mid) && _favoriteSongMids.Contains(_activeSong.Mid)) ||
                                    (_activeSong.Id > 0 && _favoriteSongIds.Contains(_activeSong.Id));
                        Application.Invoke(() => _controlBar.SetFavoriteStatus(isFav));
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("MainWindow", $"Failed to preload favorite songs cache: {ex.Message}");
                }
            });
        }

        ListenTogetherManager.Instance.PlaySongHandler = (song, offsetSec) => PlaySongAsync(song, offsetSec);
        ListenTogetherManager.Instance.PlayHandler = () => _player.TogglePauseAsync();
        ListenTogetherManager.Instance.PauseHandler = () => _player.TogglePauseAsync();
        ListenTogetherManager.Instance.SeekHandler = sec => _player.SeekAsync(sec);
        ListenTogetherManager.Instance.PlayModeChangedHandler = SetPlaybackMode;
        ListenTogetherManager.Instance.IsPlayingGetter = () => _player.IsPlaying;
        ListenTogetherManager.Instance.CurrentPositionSecondsGetter = () => _player.CurrentPositionSeconds;
        ListenTogetherManager.Instance.CurrentSongGetter = () => _activeSong;
        ListenTogetherManager.Instance.RoomChanged += _ => Application.Invoke(UpdateListenTogetherStatusUi);
        ListenTogetherManager.Instance.SpaceStatsUpdated += _ => Application.Invoke(UpdateListenTogetherStatusUi);
        ListenTogetherManager.Instance.StatusMessageRequested += msg => Application.Invoke(() => _controlBar.UpdateStatus(msg));

        RestorePlaybackState();
        UpdateSidebarLayout();
        UpdateFooterLayout();
    }

    public void UpdateFooterLayout()
    {
        if (_footerButtons.Count < 11) return;

        int width = Viewport.Width > 0 ? Viewport.Width : (Application.Driver?.Cols ?? 120);
        bool isTogetherActive = _listenTogetherStatusLabel.Visible;
        int reservedRight = isTogetherActive ? 18 : 0;
        _footerBar.Width = Dim.Fill(reservedRight);

        int availableWidth = width - reservedRight;
        bool showAll = availableWidth >= 108;
        bool show80 = availableWidth >= 80;
        bool show62 = availableWidth >= 62;

        _footerButtons[0].Text = showAll ? _footerButtons[0].FullText : _footerButtons[0].ShortText;
        _footerButtons[0].Visible = true;

        _footerButtons[1].Visible = true;
        _footerButtons[2].Visible = show80;
        _footerButtons[3].Visible = show62;

        _footerButtons[4].Text = showAll ? _footerButtons[4].FullText : _footerButtons[4].ShortText;
        _footerButtons[4].Visible = show62;

        _footerButtons[5].Visible = true;
        _footerButtons[6].Visible = show62;
        _footerButtons[7].Visible = show62;
        _footerButtons[8].Visible = showAll;
        _footerButtons[9].Visible = show80;

        _footerButtons[10].Text = showAll ? _footerButtons[10].FullText : _footerButtons[10].ShortText;
        _footerButtons[10].Visible = show62;

        int curX = 0;
        foreach (var btn in _footerButtons)
        {
            if (btn.Visible)
            {
                btn.X = curX;
                curX += btn.Text.GetVisualWidth() + 2;
            }
        }
        _footerBar.SetNeedsLayout();
        _footerBar.SetNeedsDraw();
    }

    public void UpdateSidebarLayout()
    {
        if (_isNowPlayingViewActive || _isAodMode) return;

        int totalHeight = Viewport.Height > 0 ? Viewport.Height : (Application.Driver?.Rows ?? 25);
        int bottomReserve = _isImmersiveMode ? 0 : 5;
        int topOffset = _isImmersiveMode ? 0 : 1;
        int availableHeight = totalHeight - topOffset - bottomReserve;

        const int coverBoxHeight = 8;
        bool canShowCover = availableHeight >= (12 + coverBoxHeight) && TerminalImageHelper.IsImageSupported;
        if (canShowCover)
        {
            _sidebarFrame.Height = Dim.Fill(bottomReserve + coverBoxHeight);
            _miniCoverView.Visible = true;
            _miniCoverView.Y = Pos.Bottom(_sidebarFrame);
            _miniCoverView.Height = coverBoxHeight;
            _miniCoverView.TriggerRenderDelayed();
        }
        else
        {
            _sidebarFrame.Height = Dim.Fill(bottomReserve);
            _miniCoverView.Visible = false;
            _miniCoverView.ClearCover();
        }
    }

    private void RestorePlaybackState()
    {
        try
        {
            PlaybackQueueService.Instance.LoadQueue();
            var queueSongs = PlaybackQueueService.Instance.ActiveSongs;
            var queueIdx = PlaybackQueueService.Instance.CurrentIndex;

            Song? lastSong = UserSession.Current.LastPlayedSong;
            if (lastSong == null && queueSongs.Count > 0 && queueIdx >= 0 && queueIdx < queueSongs.Count)
            {
                lastSong = queueSongs[queueIdx];
                UserSession.Current.LastPlayedSong = lastSong;
            }

            if (queueSongs.Count > 0)
            {
                _songListView.SetSongs(queueSongs.ToList(), $"播放队列 · 共 {queueSongs.Count} 首");
                if (queueIdx >= 0 && queueIdx < queueSongs.Count)
                {
                    _songListView.SelectRow(queueIdx);
                    _songListView.SetPlayingSong(queueSongs[queueIdx].Mid);
                }
            }

            if (lastSong != null)
            {
                _activeSong = lastSong;
                _controlBar.SetCurrentSong(lastSong);
                _controlBar.SetLocalMode(lastSong.IsLocal || lastSong.IsWebDav);
                _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier));
                _mprisService.UpdateSong(lastSong);
                if (lastSong.Duration > 0 && UserSession.Current.LastPlaybackPositionSeconds > 0)
                {
                    UpdateProgress(UserSession.Current.LastPlaybackPositionSeconds);
                }
                if (_standaloneWebServer != null)
                {
                    _standaloneWebServer.CurrentSong = lastSong;
                    _standaloneWebServer.TotalDurationSeconds = lastSong.Duration;
                    _standaloneWebServer.CurrentPositionSeconds = UserSession.Current.LastPlaybackPositionSeconds;
                    _standaloneWebServer.ActualQualityTier = _actualQualityTier;
                    _standaloneWebServer.PreferredQualityTier = _preferredQualityTier;
                    _standaloneWebServer.BroadcastState("sync");
                }
                UpdateLyricMatchButtonHighlight();

                // 预加载恢复曲目的全屏信息、封面与歌词
                _nowPlayingView.SetSong(lastSong, AudioQualityHelper.GetBadge(_actualQualityTier));
                _miniCoverView.SetSong(lastSong, AudioQualityHelper.GetBadge(_actualQualityTier));
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var cover = await TerminalImageHelper.EnsureSongCoverAsync(lastSong).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(cover))
                        {
                            _currentCoverFilePath = cover;
                            _mprisService.UpdateCover(cover);
                            Application.Invoke(() =>
                            {
                                _nowPlayingView.UpdateCover(cover);
                                _miniCoverView.UpdateCover(cover);
                            });
                        }

                        List<LyricLine> lyrics;
                        if (lastSong.IsWebDav && !string.IsNullOrEmpty(lastSong.WebDavHref))
                        {
                            var server = WebDavService.GetActiveServer();
                            lyrics = server != null ? await WebDavService.EnsureLyricsAsync(server, lastSong).ConfigureAwait(false) : [];
                        }
                        else if (lastSong.IsLocal)
                        {
                            lyrics = await LocalMusicService.GetLyricsAsync(lastSong).ConfigureAwait(false);
                        }
                        else
                        {
                            lyrics = await MusicApi.GetLyricsAsync(lastSong.Mid).ConfigureAwait(false);
                        }

                        if (lyrics.Count > 0)
                        {
                            Application.Invoke(() =>
                            {
                                _currentLyrics.Clear();
                                _currentLyrics.AddRange(lyrics);
                                _nowPlayingView.SetLyrics(lyrics, _showTranslation);
                                RefreshLyricListView();
                                UpdateLyrics(UserSession.Current.LastPlaybackPositionSeconds);
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Debug("MainWindow", $"RestorePlaybackState async failed: {ex.Message}");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainWindow", $"Failed to restore playback state: {ex.Message}");
        }
    }

    private static readonly int s_mainThreadId = Environment.CurrentManagedThreadId;

    internal void RunModalDialog(IRunnable dlg)
    {
        if (Environment.CurrentManagedThreadId == s_mainThreadId)
        {
            RunModalDialogInternal(dlg);
        }
        else
        {
            using var doneEvent = new ManualResetEventSlim(false);
            Application.Invoke(() =>
            {
                try
                {
                    RunModalDialogInternal(dlg);
                }
                finally
                {
                    doneEvent.Set();
                }
            });
            doneEvent.Wait();
        }
    }

    private void RunModalDialogInternal(IRunnable dlg)
    {
        var prevModal = _activeModalDialog;
        _activeModalDialog = dlg;
        TerminalImageHelper.DeleteKittyImage(TerminalImageHelper.ImageIdNowPlaying);
        TerminalImageHelper.DeleteKittyImage(TerminalImageHelper.ImageIdArtistDetail);
        try
        {
            Application.Run(dlg);
        }
        finally
        {
            _activeModalDialog = prevModal;
            _lastUserActivityTick = Environment.TickCount64;
            if (_isNowPlayingViewActive && _nowPlayingView.Visible)
            {
                _nowPlayingView.RestoreCoverAfterDialog();
            }
            else
            {
                if (_artistAlbumDetailView.Visible)
                {
                    _artistAlbumDetailView.TriggerImageRenderDelayed();
                }
                if (_miniCoverView.Visible)
                {
                    _miniCoverView.TriggerRenderDelayed();
                }
            }
        }
    }

    private async Task SeekPlaybackPositionAsync(double targetSec)
    {
        double totalSec = _player.TotalDurationSeconds > 0
            ? _player.TotalDurationSeconds
            : (_activeSong?.Duration > 0 ? _activeSong.Duration : (_standaloneWebServer?.TotalDurationSeconds ?? 0));

        if (totalSec > 0)
        {
            targetSec = Math.Clamp(targetSec, 0, totalSec);
        }

        if (ListenTogetherManager.Instance.IsInRoom && !ListenTogetherManager.Instance.IsSyncingFromRemote)
        {
            ListenTogetherManager.Instance.HandleLocalAction(cmd: 7, offsetMs: (long)(targetSec * 1000));
        }

        if (_isTuiAudioDisabled)
        {
            _webVirtualPosition = targetSec;
            if (_standaloneWebServer != null && _standaloneWebServer.IsRunning)
            {
                _standaloneWebServer.CurrentPositionSeconds = targetSec;
                _standaloneWebServer.BroadcastState("seek");
            }
            Application.Invoke(() =>
            {
                UpdateProgress(targetSec);
                UpdateLyrics(targetSec);
            });
        }
        else
        {
            await _player.SeekAsync(targetSec);
            if (_standaloneWebServer != null && _standaloneWebServer.IsRunning)
            {
                _standaloneWebServer.CurrentPositionSeconds = targetSec;
                _standaloneWebServer.BroadcastState("seek");
            }
            Application.Invoke(() =>
            {
                UpdateProgress(targetSec);
                UpdateLyrics(targetSec);
            });
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                DisableWebAodWatchdog();
                if (_standaloneWebServer != null)
                {
                    if (_standaloneWebServer.IsRunning)
                    {
                        _standaloneWebServer.Stop();
                    }
                    _standaloneWebServer.Dispose();
                    _standaloneWebServer = null;
                }
            }
            catch { }

            try
            {
                _connectMdns?.Dispose();
                _connectMdns = null;
                if (_connectServer != null)
                {
                    if (_connectServer.IsRunning)
                    {
                        _connectServer.Stop();
                    }
                    _connectServer.Dispose();
                    _connectServer = null;
                }
            }
            catch { }

            if (_macEventPumpTimeoutToken != null)
            {
                Application.RemoveTimeout(_macEventPumpTimeoutToken);
                _macEventPumpTimeoutToken = null;
            }

            try { _mprisService.Dispose(); } catch { }
            try { _player.Dispose(); } catch { }
            try { UserSession.Current.Save(); } catch { }
            try { PlaybackQueueService.Instance.SaveQueue(); } catch { }
        }
        base.Dispose(disposing);
    }

    #region Layout & Top Right Controls

    private static string GetUserStatusText()
    {
        if (UserSession.Current.IsLoggedIn)
        {
            var name = string.IsNullOrEmpty(UserSession.Current.Nick) ? UserSession.Current.Uin : UserSession.Current.Nick;
            if (UserSession.Current.IsSvip)
            {
                var lvl = UserSession.Current.VipLevel > 0 ? $" V{UserSession.Current.VipLevel}" : "";
                return $"[U] {name} SVIP{lvl}";
            }
            if (UserSession.Current.IsVip)
            {
                var lvl = UserSession.Current.VipLevel > 0 ? $" V{UserSession.Current.VipLevel}" : "";
                return $"[U] {name} 绿钻{lvl}";
            }
            return $"[U] {name}";
        }
        return "[U] 登录";
    }

    /// <summary>
    /// 动态刷新顶部右上角按钮（主题、Web 协同、账号状态、识曲与帮助按钮）的防重叠独立布局
    /// 自右向左依次排列：[主题] -> [?] 帮助 -> [W] Web -> [U] 账号 -> [R] 识曲
    /// </summary>
    internal void UpdateTopRightButtonsLayout()
    {
        if (_userStatusBtn == null || _recognizeBtn == null || _webBtn == null || _themeBtn == null || _helpBtn == null || _searchField == null ||
            _searchSongsBtn == null || _searchPlaylistsBtn == null || _searchAlbumsBtn == null || _searchUsersBtn == null) return;

        // 最右侧：主题切换按钮 [主题:自动] / [主题:亮色] / [主题:暗色] (右侧保留 1 列安全留白)
        var themeText = GetThemeButtonText();
        _themeBtn.Text = themeText;
        int themeBtnWidth = themeText.GetVisualWidth();
        int themeAnchorOffset = themeBtnWidth + 1;
        _themeBtn.X = Pos.AnchorEnd(themeAnchorOffset);

        // 帮助按钮 [?] 帮助常驻显示在主题按钮左侧，间隔 2 列
        const string helpText = "[?] 帮助";
        _helpBtn.Text = helpText;
        int helpBtnWidth = helpText.GetVisualWidth();
        int helpAnchorOffset = themeAnchorOffset + 2 + helpBtnWidth;
        _helpBtn.X = Pos.AnchorEnd(helpAnchorOffset);

        // Web 协同按钮 [W] Web (排在帮助按钮左侧，间隔 2 列)
        var isWebRunning = (_standaloneWebServer?.IsRunning == true) || (_player is WebPlayer);
        var webText = isWebRunning ? "[W] Web:开" : "[W] Web";
        _webBtn.Text = webText;
        int webBtnWidth = webText.GetVisualWidth();
        int webAnchorOffset = helpAnchorOffset + 2 + webBtnWidth;
        _webBtn.X = Pos.AnchorEnd(webAnchorOffset);

        // 账号按钮 [U] 登录 / [U] 账号: ... (排在 Web 按钮左侧，间隔 2 列)
        var statusText = GetUserStatusText();
        _userStatusBtn.Text = statusText;
        int userBtnWidth = statusText.GetVisualWidth();
        int userAnchorOffset = webAnchorOffset + 2 + userBtnWidth;
        _userStatusBtn.X = Pos.AnchorEnd(userAnchorOffset);

        // 识曲按钮 [R] 识曲 (排在账号按钮左侧，间隔 2 列)
        const string recText = "[R] 识曲";
        _recognizeBtn.Text = recText;
        int recBtnWidth = recText.GetVisualWidth();
        int recAnchorOffset = userAnchorOffset + 2 + recBtnWidth;
        _recognizeBtn.X = Pos.AnchorEnd(recAnchorOffset);

        // 上下文操作按钮动态布局（[1...] [2...] [3...]）
        int contextButtonsWidth = 0;
        if (_searchSongsBtn?.Visible == true)
        {
            contextButtonsWidth += _searchSongsBtn.Text.ToString().GetVisualWidth() + 1;
        }
        if (_searchPlaylistsBtn?.Visible == true)
        {
            contextButtonsWidth += _searchPlaylistsBtn.Text.ToString().GetVisualWidth() + 1;
        }
        if (_searchAlbumsBtn?.Visible == true)
        {
            contextButtonsWidth += _searchAlbumsBtn.Text.ToString().GetVisualWidth() + 1;
        }
        if (_searchUsersBtn?.Visible == true)
        {
            contextButtonsWidth += _searchUsersBtn.Text.ToString().GetVisualWidth() + 1;
        }

        int categoryOffset = contextButtonsWidth > 0 ? contextButtonsWidth + 2 : 2;
        _searchField.Width = Dim.Fill(recAnchorOffset + categoryOffset);

        Pos currentX = Pos.Right(_searchField) + 1;
        if (_searchSongsBtn?.Visible == true)
        {
            _searchSongsBtn.X = currentX;
            currentX = Pos.Right(_searchSongsBtn) + 1;
        }
        if (_searchPlaylistsBtn?.Visible == true)
        {
            _searchPlaylistsBtn.X = currentX;
            currentX = Pos.Right(_searchPlaylistsBtn) + 1;
        }
        if (_searchAlbumsBtn?.Visible == true)
        {
            _searchAlbumsBtn.X = currentX;
            currentX = Pos.Right(_searchAlbumsBtn) + 1;
        }
        if (_searchUsersBtn?.Visible == true)
        {
            _searchUsersBtn.X = currentX;
        }

        SetNeedsLayout();
    }

    private static string GetThemeButtonText()
    {
        var mode = Models.UserConfig.Current.ThemeMode?.ToLowerInvariant() ?? "auto";
        return mode switch
        {
            "light" => "[H] 主题:亮色",
            "dark" => "[H] 主题:暗色",
            _ => "[H] 主题:自动"
        };
    }

    private void HandleThemeButtonClicked()
    {
        var current = Models.UserConfig.Current.ThemeMode?.ToLowerInvariant() ?? "auto";
        string nextMode = current switch
        {
            "auto" => "light",
            "light" => "dark",
            "dark" => "auto",
            _ => "auto"
        };
        Models.UserConfig.Current.ThemeMode = nextMode;
        Models.UserConfig.Current.Save();

        MikuTheme.ApplyTheme(nextMode);
        ApplyCurrentThemeToMainWindow();

        string display = nextMode switch
        {
            "light" => "亮色",
            "dark" => "暗色",
            _ => "自动"
        };
        _controlBar?.UpdateStatus($"已切换主题模式: {display}");
    }

    private void ApplyCurrentThemeToMainWindow()
    {
        MikuTheme.ApplyTo(this, MikuTheme.Base);
        _themeBtn.SetScheme(MikuTheme.Base);
        _webBtn.SetScheme(MikuTheme.Base);
        _userStatusBtn.SetScheme(MikuTheme.Base);
        _recognizeBtn.SetScheme(MikuTheme.Base);
        _searchField.SetScheme(MikuTheme.Base);

        _sidebarTitleLabel.SetScheme(MikuTheme.TitleHighlight);
        _songListTitleLabel.SetScheme(MikuTheme.TitleHighlight);
        _lyricTitleLabel.SetScheme(MikuTheme.TitleHighlight);

        UpdateFrameBorderHighlights();
        UpdateTopRightButtonsLayout();

        _sidebarList.SetScheme(MikuTheme.Base);
        _sidebarList.SetNeedsDraw();

        _songListView.RefreshTheme();
        _controlBar.RefreshTheme();
        _nowPlayingView.RefreshTheme();
        _songCommentView.RefreshTheme();
        _miniCoverView.SetScheme(MikuTheme.FrameBorderDim);
        _miniCoverView.SetNeedsDraw();
        foreach (var btn in _footerButtons)
        {
            btn.UpdateScheme();
        }

        if (_artistAlbumDetailView.Visible)
        {
            _artistAlbumDetailView.ApplyInnerScheme();
        }

        SetNeedsDraw();
        SetNeedsLayout();
    }

    private async Task OnContextAction1Async()
    {
        if (_currentViewMode == ViewMode.Search)
        {
            await SwitchSearchCategoryAsync(SearchCategory.Songs);
        }
        else if (_currentViewMode == ViewMode.ArtistDetail)
        {
            await ToggleSingerSubModeAsync();
        }
        else if (_currentViewMode == ViewMode.LocalMusic)
        {
            ShowAddFolderDialog();
        }
        else if (_currentViewMode == ViewMode.WebDav)
        {
            await ToggleWebDavViewModeAsync();
        }
    }

    private async Task OnContextAction2Async()
    {
        if (_currentViewMode == ViewMode.Search)
        {
            await SwitchSearchCategoryAsync(SearchCategory.Playlists);
        }
        else if (_currentViewMode == ViewMode.ArtistDetail)
        {
            await ToggleSingerSongOrderAsync();
        }
        else if (_currentViewMode == ViewMode.LocalMusic)
        {
            await RescanLocalMusicAsync();
        }
        else if (_currentViewMode == ViewMode.WebDav)
        {
            if (_isWebDavFlatMode)
            {
                await ScanWebDavMetadataAsync();
            }
            else
            {
                await ImportCurrentWebDavFolderAsync();
            }
        }
    }

    private async Task OnContextAction3Async()
    {
        if (_currentViewMode == ViewMode.Search)
        {
            await SwitchSearchCategoryAsync(SearchCategory.Albums);
        }
        else if (_currentViewMode == ViewMode.ArtistDetail)
        {
            await ToggleSingerFavoriteAsync();
        }
        else if (_currentViewMode == ViewMode.LocalMusic)
        {
            ShowFolderManageDialog();
        }
        else if (_currentViewMode == ViewMode.WebDav)
        {
            ShowWebdavManageDialog();
        }
    }

    private async Task OnContextAction4Async()
    {
        if (_currentViewMode == ViewMode.Search)
        {
            await SwitchSearchCategoryAsync(SearchCategory.Users);
        }
    }

    internal void UpdateSearchCategoryVisibility(bool visible = true)
    {
        _ = visible;
        UpdateTopContextButtons();
    }

    internal void UpdateSearchCategoryButtons()
    {
        UpdateTopContextButtons();
    }

    internal void UpdateTopContextButtons()
    {
        if (_searchSongsBtn == null || _searchPlaylistsBtn == null || _searchAlbumsBtn == null || _searchUsersBtn == null) return;

        if (_isImmersiveMode || _isNowPlayingViewActive || _isAodMode)
        {
            _searchSongsBtn.Visible = false;
            _searchPlaylistsBtn.Visible = false;
            _searchAlbumsBtn.Visible = false;
            _searchUsersBtn.Visible = false;
            UpdateTopRightButtonsLayout();
            return;
        }

        switch (_currentViewMode)
        {
            case ViewMode.Search:
                _searchSongsBtn.Text = "[1单曲]";
                _searchPlaylistsBtn.Text = "[2歌单]";
                _searchAlbumsBtn.Text = "[3专辑]";
                _searchUsersBtn.Text = "[4用户]";

                _searchSongsBtn.Visible = true;
                _searchPlaylistsBtn.Visible = true;
                _searchAlbumsBtn.Visible = true;
                _searchUsersBtn.Visible = true;

                _searchSongsBtn.SetScheme(_searchCategory == SearchCategory.Songs ? MikuTheme.SearchCategoryActive : MikuTheme.SearchCategoryDim);
                _searchPlaylistsBtn.SetScheme(_searchCategory == SearchCategory.Playlists ? MikuTheme.SearchCategoryActive : MikuTheme.SearchCategoryDim);
                _searchAlbumsBtn.SetScheme(_searchCategory == SearchCategory.Albums ? MikuTheme.SearchCategoryActive : MikuTheme.SearchCategoryDim);
                _searchUsersBtn.SetScheme(_searchCategory == SearchCategory.Users ? MikuTheme.SearchCategoryActive : MikuTheme.SearchCategoryDim);
                break;

            case ViewMode.ArtistDetail:
                _searchSongsBtn.Text = _singerSubMode == SingerSubMode.Songs ? "[1专辑]" : "[1歌曲]";
                _searchPlaylistsBtn.Text = _singerSongOrder == 1 ? "[2最新]" : "[2热门]";

                bool isSingerFav = !string.IsNullOrEmpty(_currentSingerMid) && UserSession.Current.FavoriteSingers.Contains(_currentSingerMid);
                _searchAlbumsBtn.Text = isSingerFav ? "[3已关注]" : "[3关注]";

                _searchSongsBtn.Visible = true;
                _searchPlaylistsBtn.Visible = _singerSubMode == SingerSubMode.Songs;
                _searchAlbumsBtn.Visible = true;
                _searchUsersBtn.Visible = false;

                _searchSongsBtn.SetScheme(MikuTheme.SearchCategoryDim);
                _searchPlaylistsBtn.SetScheme(MikuTheme.SearchCategoryDim);
                _searchAlbumsBtn.SetScheme(isSingerFav ? MikuTheme.SearchCategoryActive : MikuTheme.SearchCategoryDim);
                break;

            case ViewMode.LocalMusic:
                _searchSongsBtn.Text = "[A添加目录]";
                _searchPlaylistsBtn.Text = "[R重新扫描]";
                _searchAlbumsBtn.Text = "[F管理目录]";

                _searchSongsBtn.Visible = true;
                _searchPlaylistsBtn.Visible = true;
                _searchAlbumsBtn.Visible = true;
                _searchUsersBtn.Visible = false;

                _searchSongsBtn.SetScheme(MikuTheme.SearchCategoryDim);
                _searchPlaylistsBtn.SetScheme(MikuTheme.SearchCategoryDim);
                _searchAlbumsBtn.SetScheme(MikuTheme.SearchCategoryDim);
                break;

            case ViewMode.WebDav:
                _searchSongsBtn.Text = _isWebDavFlatMode ? "[D目录树]" : "[D平铺曲库]";
                _searchPlaylistsBtn.Text = _isWebDavFlatMode ? "[S嗅探元数据]" : "[A导入目录]";
                _searchAlbumsBtn.Text = "[F管理站点]";

                _searchSongsBtn.Visible = true;
                _searchPlaylistsBtn.Visible = true;
                _searchAlbumsBtn.Visible = true;
                _searchUsersBtn.Visible = false;

                _searchSongsBtn.SetScheme(MikuTheme.SearchCategoryDim);
                _searchPlaylistsBtn.SetScheme(MikuTheme.SearchCategoryDim);
                _searchAlbumsBtn.SetScheme(MikuTheme.SearchCategoryDim);
                break;

            default:
                _searchSongsBtn.Visible = false;
                _searchPlaylistsBtn.Visible = false;
                _searchAlbumsBtn.Visible = false;
                _searchUsersBtn.Visible = false;
                break;
        }

        UpdateTopRightButtonsLayout();

        _searchSongsBtn.SetNeedsDraw();
        _searchPlaylistsBtn.SetNeedsDraw();
        _searchAlbumsBtn.SetNeedsDraw();
        _searchUsersBtn.SetNeedsDraw();
    }

    public void UpdateLyricTitle(string text)
    {
        Application.Invoke(() =>
        {
            _lyricTitleLabel.Text = string.IsNullOrEmpty(text) ? " 歌词 " : $" {text} ";
            _lyricTitleLabel.SetNeedsDraw();
            _lyricFrame.SetNeedsDraw();
        });
    }

    #endregion

    #region User Actions (QuickSearch, Notification, Export)

    private void ToggleQuickSearch()
    {
        if (_isSearchActive) return;

        if (_quickSearchBar.Visible)
        {
            _quickSearchBar.Dismiss();
        }
        else
        {
            _quickSearchBar.ShowAndFocus();
        }
    }

    private void ToggleDesktopNotification()
    {
        UserConfig.Current.EnableSongSwitchNotification = !UserConfig.Current.EnableSongSwitchNotification;
        UserConfig.Current.Save();
        string stateStr = UserConfig.Current.EnableSongSwitchNotification ? "已开启" : "已关闭";
        if (!DesktopNotificationService.Instance.IsAvailable && UserConfig.Current.EnableSongSwitchNotification)
        {
            _controlBar.UpdateStatus("[桌面通知] 当前系统环境未检测到可用的 D-Bus 通知服务");
        }
        else
        {
            _controlBar.UpdateStatus($"[桌面通知] 切歌气泡已{stateStr} (按 B 切换)");
        }
        AppLogger.Info("MainWindow", $"Desktop song switch notification toggled: {stateStr}");
    }

    private void ToggleLoudnessNormalization()
    {
        UserConfig.Current.EnableLoudnessNormalization = !UserConfig.Current.EnableLoudnessNormalization;
        UserConfig.Current.Save();

        bool enabled = UserConfig.Current.EnableLoudnessNormalization;
        _loudnessButton?.SetTexts(
            enabled ? "[X]响度均衡:开" : "[X]响度均衡:关",
            enabled ? "[X]响度:开" : "[X]响度:关");
        UpdateFooterLayout();
        ApplyCurrentLoudnessGain();

        AppLogger.Info("MainWindow", $"Loudness normalization toggled: {(enabled ? "ON" : "OFF")}");
    }

    private void ApplyCurrentLoudnessGain(Song? targetSong = null, AudioQualityTier? targetTier = null)
    {
        var song = targetSong ?? _activeSong;
        var tier = targetTier ?? _actualQualityTier;
        if (song != null && song.Loudness == null && !song.IsPureLocalOrWebDav)
        {
            song.Loudness = MusicApi.GetCachedLoudness(song.Mid);
        }

        int sourceChannels = tier == AudioQualityTier.Atmos ? 6 : 2;
        float linearGain = LoudnessNormalizer.ComputeLinearGain(
            song?.Loudness,
            UserConfig.Current.EnableLoudnessNormalization,
            sourceChannels);
        _player.SetLoudnessGain(linearGain);
    }

    #endregion
}
