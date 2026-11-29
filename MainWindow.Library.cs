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
        // ===================== 单个删除 =====================
        /// <summary>删文件（可选）+ 移除条目 + 修正状态 + 落盘。</summary>
        private async Task DeleteAndTidy(Song? song, bool 删文件 = true, bool DeletePermanently = false)
        {
            if (song == null) return;
            if (删文件)
            {
                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(song.FullName);
                    await file.DeleteAsync(DeletePermanently ? StorageDeleteOption.PermanentDelete : StorageDeleteOption.Default);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"删除失败: {song.Name} - {ex.Message}");
                    await ShowHint("删除失败", "文件可能正被占用，没有从列表里移除。", lvPlayList.XamlRoot);
                    return;
                }
            }
            int 索引 = allsong.IndexOf(song);
            allsong.Remove(song);
            _visibleSongs.Remove(song);              // 增量通知：只重画这一行，不做全量重绑
            await RemoveFromWhitelist(new[] { song });    // 用户主动移出的，就别让扫描再带回来
            if (索引 == _currentIndex) StopAndCleanup();
            else if (索引 >= 0 && 索引 < _currentIndex) _currentIndex--;
            if (_currentIndex >= allsong.Count) _currentIndex = allsong.Count > 0 ? allsong.Count - 1 : 0;
            FixCurrentIndex();
            await SaveCache();
        }
        // ===================== 批量删除 / 移出 =====================
        private async void intolist(object sender, RoutedEventArgs e)
        {
            var 要移除的歌 = GetCheckedSongs();
            if (要移除的歌.Count == 0) return;
            await RemoveManyAndTidy(要移除的歌);   // 只动列表，不删文件
        }
        public async void DeletePermanently_Click(object sender, RoutedEventArgs e)
        {
            var 要删除的歌 = GetCheckedSongs();
            if (要删除的歌.Count == 0) return;
            string 提示语 = 要删除的歌.Count == 1
                ? $"DeletePermanently《{要删除的歌[0].Name}》？\n\n此操作不进回收站，删了就是真没了。"
                : $"永久删除选中的 {要删除的歌.Count} 首歌曲？\n\n此操作不进回收站，删了就是真没了。";
            var d = new ContentDialog
            {
                Title = "确认删除",
                Content = 提示语,
                PrimaryButtonText = "确定",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = lvPlayList.XamlRoot
            };
            if (await d.ShowAsync() != ContentDialogResult.Primary) return;
            var 删成功 = new List<Song>();
            foreach (var song in 要删除的歌)
            {
                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(song.FullName);
                    await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
                    删成功.Add(song);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"删除失败: {song.Name} - {ex.Message}");
                }
            }
            if (删成功.Count > 0) await RemoveManyAndTidy(删成功);
        }
        /// <summary>批量从列表移除，统一处理“正在播的被删”和索引对齐。</summary>
        private async Task RemoveManyAndTidy(List<Song> 名单)
        {
            var 正在播放的歌 = UpdateCurrentSong();
            bool 删了正在播的 = 正在播放的歌 != null && 名单.Contains(正在播放的歌);
            foreach (var song in 名单)
            {
                allsong.Remove(song);
                _visibleSongs.Remove(song);              // 同样是增量移除，不整表重建
                song.IsChecked = false;
            }
            await RemoveFromWhitelist(名单);
            UpdateSelectionHint();   // 批量移出后勾选已清空，提示跟着归零
            if (删了正在播的)
            {
                StopAndCleanup();
                _currentIndex = 0;
            }
            else if (正在播放的歌 != null)
            {
                _currentIndex = Math.Max(0, allsong.IndexOf(正在播放的歌));
            }
            if (_currentIndex >= allsong.Count) _currentIndex = allsong.Count > 0 ? allsong.Count - 1 : 0;
            FixCurrentIndex();
            await SaveCache();
        }
        // ===================== 管理模式 =====================
        private void ToggleManageMode_Click(object sender, RoutedEventArgs e)
        {
            bool 进管理 = lvPlayList.Visibility == Visibility.Visible;
            lvPlayList.Visibility = 进管理 ? Visibility.Collapsed : Visibility.Visible;
            SongListView.Visibility = 进管理 ? Visibility.Visible : Visibility.Collapsed;
            ManageActionPanel.Visibility = 进管理 ? Visibility.Visible : Visibility.Collapsed;
            ManageButton.Content = 进管理 ? "完成" : "管理";
            if (!进管理)
            {
                foreach (var song in allsong) song.IsChecked = false;
                allchecked.IsChecked = false;
            }
            else
            {
                UpdateSelectionHint();
            }
        }
        /// <summary>管理模式下刷新"已选 N 首"。只在点击勾选时算一次，不在扫描/渲染路径上。</summary>
        private void UpdateSelectionHint()
        {
            int 已选 = allsong.Count(s => s.IsChecked);
            SelectionHint.Text = 已选 == 0 ? "未选择" : $"已选择 {已选} 首";
        }
        private void selectall(object sender, RoutedEventArgs e)
        {
            bool 全选 = allchecked.IsChecked == true;
            foreach (var song in allsong) song.IsChecked = 全选;   // 属性会通知，不用重建列表
            UpdateSelectionHint();
        }
        private void selec(object sender, RoutedEventArgs e)
        {
            allchecked.IsChecked = allsong.Count > 0 && allsong.All(s => s.IsChecked);
            UpdateSelectionHint();
        }
        // ===================== 拖放 =====================
        /// <summary>拖着文件经过窗口时：只接受 StorageItems，并显示"松手加入"。</summary>
        private void Window_DragOver(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "松手加入歌单";
            e.DragUIOverride.IsContentVisible = true;
        }

        private void Window_DragEnter(object sender, DragEventArgs e) => title.Text = "松手加入歌单";

        private void Window_DragLeave(object sender, DragEventArgs e) => RestoreTitle();

        /// <summary>松手：文件和文件夹都收，文件夹递归扫。</summary>
        private async void Window_Drop(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

            var 新增 = new List<Song>();
            var 已有 = new HashSet<string>(allsong.Select(s => s.FullName), StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var item in await e.DataView.GetStorageItemsAsync())
                {
                    if (item is StorageFile file)
                    {
                        // 从压缩包 / 邮件里拖出来的虚拟文件没有真实路径，跳过
                        if (string.IsNullOrEmpty(file.Path)) continue;
                        var 扩展 = Path.GetExtension(file.Path).ToLowerInvariant();
                        // .lrc 只送到歌词区，不进歌单
                        if (扩展 == ".lrc")
                        {
                            LoadLyrics(file.Path);
                            continue;
                        }
                        // 只收音频：拖进图片 / 视频不会被塞进歌单
                        if (!_audioExtensions.Contains(扩展)) continue;
                        if (已有.Add(file.Path)) AddToLibrary(新增, file.Path);
                    }
                    else if (item is StorageFolder folder)
                    {
                        foreach (var path in EnumerateAudioFiles(folder.Path))
                            if (已有.Add(path)) AddToLibrary(新增, path);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"读取拖入文件失败：{ex.Message}");
            }

            if (新增.Count == 0)
            {
                RestoreTitle();
                return;
            }

            RefreshList();
            await FillDurations(新增);    // 只给新拖进来的补时长
            await AddToDurationIndex(新增);
            await AddToWhitelist(新增);        // 手动拖进来的，扫描时不再被时长过滤清掉
            await SaveCache();

            // 标题闪一下加了几首，1.5 秒后自动恢复，不打断正在播的歌名
            string ShowHint = $"已加入 {新增.Count} 首";
            title.Text = ShowHint;
            _ = DelayRestoreTitle(ShowHint);
        }

        /// <summary>加进歌单（去重由调用方的 HashSet 负责）。</summary>
        private void AddToLibrary(List<Song> 新增, string path)
        {
            var song = new Song { FullName = path, Name = Path.GetFileName(path) };
            allsong.Add(song);
            新增.Add(song);
        }

        private void RestoreTitle()
        {
            if (mePlayer.Source == null)
            {                                       
                title.Text = "未在播放";
                return;
            }
            title.Text = allsong.ElementAtOrDefault(_currentIndex)?.Name ?? "未在播放";
        }

        private async Task DelayRestoreTitle(string ShowHint)
        {
            await Task.Delay(1500);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (title.Text == ShowHint) RestoreTitle();   // 期间如果又换了歌，就别覆盖
            });
        }

    }
}
