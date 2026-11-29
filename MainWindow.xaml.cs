using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using FileAttributes = System.IO.FileAttributes;

namespace MusicPlayer
{
    public sealed partial class MainWindow : Window
    {
        // ===================== 字段 =====================
        private readonly Random _random = new();
        private readonly DispatcherTimer _progressTimer;
        private List<Song> allsong = new();
        private int _currentIndex;
        private int _playMode;
        private bool _isSeeking;
        private bool _isSyncingSlider;              // 定时器写进度条时置位，避免又触发 seek
        private CancellationTokenSource? _searchCts;  // 搜索防抖：连续输入只算最后一次
        // 真正绑到两个 ListView 上的集合：ObservableCollection 才能"删一行只通知一行"
        private ObservableCollection<Song> _visibleSongs = new();
        private readonly MenuFlyout _songMenu = new();   // 整张列表共用一份右键菜单
        private Song? _contextSong;
        private bool isscanner;
        private static readonly string _cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "音乐播放器");
        private static readonly string _cacheFile = Path.Combine(_cacheDir, "加速启动.json");
        private static readonly string _durationIndexFile = Path.Combine(_cacheDir, "_durationIndex.json.gz");
        /// <summary>短于这个秒数的音频不进列表。时长靠 _durationIndex 记住，所以下次扫盘不用再读它们。</summary>
        private const double _minDurationSeconds = 60;
        /// <summary>路径 → 时长。包含被过滤掉的短音频，避免它们每次扫盘都被重新读一遍。</summary>
        private Dictionary<string, double> _durationIndex = new(StringComparer.OrdinalIgnoreCase);
        private static readonly string _whitelistFile = Path.Combine(_cacheDir, "_manualAdded.json");
        /// <summary>_fingerprintIndex：文件大小 + 文件名 → 时长。文件被挪了位置也能认出来，不用重读标签。</summary>
        private static readonly string _fingerprintFile = Path.Combine(_cacheDir, "时长指纹.json.gz");
        // 三个缓存各一把锁：上一次写没结束，下一次就在门口排队，绝不交叉写同一个文件
        private static readonly SemaphoreSlim _cacheLock = new(1, 1);
        private static readonly SemaphoreSlim _durationIndexLock = new(1, 1);
        private static readonly SemaphoreSlim _whitelistLock = new(1, 1);
        private static readonly SemaphoreSlim _fingerprintLock = new(1, 1);
        private int _cacheVersion;   // 连点两次删除时，让后一次覆盖前一次，别白写两遍
        /// <summary>用户手动拖进来 / 指定路径加入的歌：扫描时豁免时长过滤，不会被清掉。</summary>
        private HashSet<string> _manualAdded = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>大小|文件名 → 时长。路径变了但文件没变时，靠它直接继承时长。</summary>
        private Dictionary<string, double> _fingerprintIndex = new(StringComparer.OrdinalIgnoreCase);
        // ===================== 歌词 =====================
        private static readonly Regex _lyricTimeRegex = new(@"\[(\d+):(\d+)(?:[.:](\d+))?\]", RegexOptions.Compiled);
        private readonly List<(double 秒, TextBlock 控件)> 歌词行 = new();
        private int _currentLyricIndex = -1;
        private static readonly string[] _blacklistedDirs =
        {
            @"C:\Windows", @"C:\Program Files", @"C:\Program Files (x86)", @"C:\ProgramData"
        };
        private static readonly string[] _audioExtensionList =
        {
            "*.flac", "*.wav", "*.aiff", "*.ape", "*.wv", "*.tta",
            "*.mp3", "*.m4a", "*.aac", "*.ogg", "*.opus", "*.wma",
            "*.mpc", "*.ac3", "*.dts", "*.amr"
        };
        private static readonly HashSet<string> _audioExtensions = _audioExtensionList
            .Select(p => p.TrimStart('*').ToLowerInvariant())
            .ToHashSet();
        // ===================== 构造 =====================
        public MainWindow()
        {
            InitializeComponent();
            // 进度条的 PointerPressed / PointerReleased / ValueChanged 都在 XAML 里挂了，
            // 这里再挂一遍会重复触发，所以只保留定时器。
            _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
            _progressTimer.Tick += (s, e) => RefreshProgress();
            _progressTimer.Start();
            mePlayer.Loaded += MePlayer_Loaded;
            InitContextMenu();
            LoadTheme();
            ShowNoLyrics();
        }
        /// <summary>整张列表共用一个右键菜单，省掉每行一个 Button + 内联 MenuFlyout。</summary>
        private void InitContextMenu()
        {
            var 移除 = new MenuFlyoutItem { Text = "从列表移除" };
            移除.Click += (s, e) => OnSongContextMenu(删文件: false);
            var 删除 = new MenuFlyoutItem { Text = "删除" };
            删除.Click += (s, e) => OnSongContextMenu(删文件: true, DeletePermanently: false);
            var DeletePermanently = new MenuFlyoutItem { Text = "DeletePermanently" };
            DeletePermanently.Click += (s, e) => OnSongContextMenu(删文件: true, DeletePermanently: true);
            _songMenu.Items.Add(移除);
            _songMenu.Items.Add(删除);
            _songMenu.Items.Add(DeletePermanently);
        }
        private async void OnSongContextMenu(bool 删文件, bool DeletePermanently = false)
        {
            try
            {
                await DeleteAndTidy(_contextSong, 删文件, DeletePermanently);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"右键菜单操作失败：{ex.Message}");
            }
        }
        private void lvPlayList_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not Song song) return;
            _contextSong = song;
            _songMenu.ShowAt(lvPlayList, e.GetPosition(lvPlayList));
        }
        private void MePlayer_Loaded(object sender, RoutedEventArgs e)
        {
            var player = new MediaPlayer();
            mePlayer.SetMediaPlayer(player);
            VolumeSlider.Value = 50;
            player.Volume = 0.5;   // 好，很有精神！
            player.MediaEnded += OnMediaEnded;
            player.CommandManager.NextBehavior.EnablingRule = MediaCommandEnablingRule.Always;
            player.CommandManager.PreviousBehavior.EnablingRule = MediaCommandEnablingRule.Always;
            player.CommandManager.NextReceived += (s, e) => DispatcherQueue.TryEnqueue(() => PlayNext(null, null));
            player.CommandManager.PreviousReceived += (s, e) => DispatcherQueue.TryEnqueue(() => PlayPrevious(null, null));
            player.SystemMediaTransportControls.IsEnabled = true;
            player.MediaOpened += (s, e) => DispatcherQueue.TryEnqueue(() =>
            {
                SeekSlider.Maximum = s.NaturalDuration.TotalSeconds;
                UpdateTimeText();
            });
            player.CurrentStateChanged += (s, e) => DispatcherQueue.TryEnqueue(() => RefreshPlayButton(s.CurrentState == MediaPlayerState.Playing));
            _ = StartupFlow();
        }
        private async Task StartupFlow()
        {
            var 缓存 = await LoadCache();                 // 完整清单：老缓存里可能混着短音频
            _durationIndex = await LoadDurationIndex();
            _manualAdded = await LoadWhitelist();
            _fingerprintIndex = await LoadFingerprintIndex();

            // 老版本只有歌单缓存、没有时长索引：先用完整歌单把索引喂饱（短音频也喂），升级后不用重扫
            if (_durationIndex.Count == 0)
                foreach (var s in 缓存)
                    if (s.时长 > 0) _durationIndex[s.FullName] = s.时长;

            // 显示用的列表在这里统一过滤：短音频不露头，但手动加入的保留
            allsong = 缓存.Where(s => s.时长 >= _minDurationSeconds || _manualAdded.Contains(s.FullName)).ToList();
            RefreshList();

            if (缓存.Count == 0) await ScanAllDrives();   // 连缓存都没有才全盘扫
            // 缓存里已经有 时长 的直接用，只补缺的——不然每次启动都要重读十万个文件
            else await FillDurations(allsong.Where(s => s.时长 <= 0).ToList());

            // 启动后先"快检"再"对齐"：失效路径几秒内就从列表消失，不用等整个扫描跑完
            _ = ValidateAfterStartup();
        }
        /// <summary>启动后的两步校验：先剔除已失效路径（快），再和磁盘对账（慢）。</summary>
        private async Task ValidateAfterStartup()
        {
            await RefreshFingerprint();       // 给歌单补指纹，几十毫秒
            await QuickValidateCache();
            await DelaySilentValidate();
        }
        /// <summary>
        /// 只查"文件还在不在"（File.Exists，只看元数据不读内容），把已经挪走/删掉的条目立即从列表移除，
        /// 免得你盯着一个指向旧路径的歌单等半小时。
        /// </summary>
        private async Task QuickValidateCache()
        {
            if (allsong.Count == 0) return;
            var 失效 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var 待查 = allsong.Select(s => s.FullName).ToList();
            await Task.Run(() =>
            {
                foreach (var p in 待查)
                    if (!File.Exists(p)) lock (失效) 失效.Add(p);
            });
            if (失效.Count == 0) return;

            // 只处理"磁盘还在、文件确实没了"的：盘符都不存在说明是外接盘没挂，别动列表
            var 真失效 = 失效.Where(p => Directory.Exists(Path.GetPathRoot(p) ?? "")).ToList();
            if (真失效.Count == 0)
            {
                Debug.WriteLine($"启动快检：{失效.Count} 首找不到，但所在磁盘未挂载，跳过清理");
                return;
            }

            allsong = allsong.Where(s => !真失效.Contains(s.FullName, StringComparer.OrdinalIgnoreCase)).ToList();
            RefreshList();
            title.Text = $"发现 {真失效.Count} 首已移动或删除，正在重新扫描…";
            Debug.WriteLine($"启动快检：{真失效.Count} 首路径失效");
        }
        /// <summary>启动后延迟几秒做一次静默校验：不阻塞首屏，没差异就不刷新列表。</summary>
        private async Task DelaySilentValidate()
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            DispatcherQueue.TryEnqueue(async () => await ScanAllDrives(静默: true));
        }
        // ===================== 公共小方法 =====================
        /// <summary>按搜索框当前关键词筛选；没关键词就返回完整歌单。</summary>
        private List<Song> RefreshNowPlaying()
        {
            string 关键词 = SearchBox.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(关键词)) return allsong;
            return allsong
                .Where(s => s.Name.Contains(关键词, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        /// <summary>重建列表（搜索 / 扫描 / 批量增删后调用）：换一个集合，只触发一次重绑。</summary>
        private void RefreshList()
        {
            _visibleSongs = new ObservableCollection<Song>(RefreshNowPlaying());
            lvPlayList.ItemsSource = _visibleSongs;
            SongListView.ItemsSource = _visibleSongs;   // 两个列表共用同一份，管理模式下也同步
        }
        /// <summary>同步播放按钮的图标与提示文字。</summary>
        private void RefreshPlayButton(bool 播放中)
        {
            IconPlay.Glyph = 播放中 ? "\uE769" : "\uE768";
            ToolTipService.SetToolTip(btnpyaler, 播放中 ? "暂停" : "播放");
        }
        /// <summary>刷新“当前 / 总时长”文本。</summary>
        private void UpdateTimeText()
        {
            var mp = mePlayer.MediaPlayer;
            if (mp == null) return;
            TextTimeDisplay.Text = $"{FormatTime(mp.Position)} / {FormatTime(mp.NaturalDuration)}";
        }
        /// <summary>定时器里同步进度条（拖动时不抢，并且不反过来触发 seek）。</summary>
        private void RefreshProgress()
        {
            var mp = mePlayer.MediaPlayer;
            if (mp == null || _isSeeking) return;
            if (mp.NaturalDuration.TotalSeconds <= 0) return;
            SyncLyricsHighlight(mp.Position.TotalSeconds);
            if (Math.Abs(SeekSlider.Value - mp.Position.TotalSeconds) < 0.2) return;  // 没变化就不写，少一次布局
            _isSyncingSlider = true;
            try
            {
                SeekSlider.Value = mp.Position.TotalSeconds;
            }
            finally
            {
                _isSyncingSlider = false;
            }
            UpdateTimeText();
        }
        /// <summary>把播放位置跳到指定秒数，没有可用时长就忽略。</summary>
        private void SeekTo(double 秒)
        {
            var mp = mePlayer.MediaPlayer;
            if (mp == null || mp.NaturalDuration.TotalSeconds <= 0) return;
            var 目标 = TimeSpan.FromSeconds(秒);
            // 差得很少就别 seek 了，seek 要清解码缓冲，FLAC/APE 上会明显顿一下
            if ((mp.Position - 目标).Duration() < TimeSpan.FromMilliseconds(400)) return;
            mp.Position = 目标;
        }
        /// <summary>停止播放、清空 Source、进度归零、标题复位。</summary>
        private void StopAndCleanup()
        {
            var mp = mePlayer.MediaPlayer;
            if (mp != null)
            {
                mp.Pause();
                mp.Source = null;
                RefreshPlayButton(false);
            }
            _isSeeking = true;              // 清进度条时别触发跳转
            SeekSlider.Value = 0;
            _isSeeking = false;
            title.Text = "未在播放";
            UpdateTimeText();               // Source 已清空 → 00:00 / 00:00
        }
        /// <summary>删歌 / 换表后修正当前索引，防止越界。</summary>
        private void FixCurrentIndex()
        {
            if (allsong.Count == 0)
            {
                _currentIndex = 0;
                return;
            }
            if (_currentIndex < 0) _currentIndex = 0;
            if (_currentIndex >= allsong.Count) _currentIndex = allsong.Count - 1;
            SelectRow(_currentIndex);
        }
        /// <summary>
        /// 安全地选中列表行。列表被搜索框过滤时 Items.Count 会小于 allsong.Count，
        /// 直接赋 SelectedIndex 会抛 ArgumentException，这里统一挡掉。
        /// </summary>
        private void SelectRow(int 索引)
        {
            if (索引 < 0 || 索引 >= lvPlayList.Items.Count) return;
            if (lvPlayList.SelectedIndex == 索引) return;
            lvPlayList.SelectedIndex = 索引;
        }
        private Song? UpdateCurrentSong() => (_currentIndex >= 0 && _currentIndex < allsong.Count) ? allsong[_currentIndex] : null;
        private List<Song> GetCheckedSongs() => allsong.Where(s => s.IsChecked).ToList();
        private static string FormatTime(TimeSpan t) => $"{(int)t.TotalMinutes:D2}:{t.Seconds:D2}";
        private static async Task ShowHint(string 标题, string 内容, XamlRoot root)
        {
            var dialog = new ContentDialog
            {
                Title = 标题,
                Content = 内容,
                CloseButtonText = "知道了",
                XamlRoot = root
            };
            await dialog.ShowAsync();
        }
    }
}
