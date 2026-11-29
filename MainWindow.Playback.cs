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
        // ===================== 播放控制 =====================
        public void PlayAt(int 我该如何存在)
        {
            if (allsong.Count == 0) return;
            if (我该如何存在 < 0 || 我该如何存在 >= allsong.Count) return;
            _currentIndex = 我该如何存在;
            var songs = allsong[我该如何存在];
            // Source → 包成 MediaPlaybackItem → 喂元数据
            var source = MediaSource.CreateFromUri(new Uri(songs.FullName, UriKind.Absolute));
            var item = new MediaPlaybackItem(source);
            mePlayer.Source = item;
            var props = item.GetDisplayProperties();
            props.Type = MediaPlaybackType.Music;
            props.MusicProperties.Title = songs.Name;
            props.MusicProperties.Artist = "未知艺术家";   // 想显示歌手就扩展 Song 类
            item.ApplyDisplayProperties(props);
            title.Text = songs.Name;
            mePlayer.MediaPlayer.Play();
            SelectRow(我该如何存在);
            RefreshPlayButton(true);
            TryLoadLyrics(songs.FullName);   // 同名 .lrc → 内嵌歌词 → ShowNoLyrics
        }
        public void OnMediaEnded(MediaPlayer player, object args)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                switch (_playMode)
                {
                    case 0: PlayNext(null, null); break;   // 顺序
                    case 1: PlayRandom(); break;              // 随机
                    case 2: ReplayCurrent(); break;              // 单曲
                    default: return;
                }
            });
        }
        public void PlayFromSelection()
        {
            int startIndex = lvPlayList.SelectedItem != null ? lvPlayList.SelectedIndex : (allsong.Count > 0 ? 0 : -1);
            if (startIndex != -1) PlayAt(startIndex);
        }
        public void PlayPrevious(object? sender, RoutedEventArgs? e)
        {
            if (allsong.Count == 0) return;
            _currentIndex = _currentIndex <= 0 ? allsong.Count - 1 : _currentIndex - 1;
            PlayCurrent();
        }
        public void PlayNext(object? sender, RoutedEventArgs? e)
        {
            if (allsong.Count == 0) return;
            _currentIndex = (_currentIndex + 1) % allsong.Count;
            PlayCurrent();
        }
        public void PlayCurrent()
        {
            SelectRow(_currentIndex);
            PlayAt(_currentIndex);
        }
        public void PlayRandom()
        {
            if (allsong.Count == 0) return;
            int nextIndex;
            do
            {
                nextIndex = _random.Next(allsong.Count);
            } while (nextIndex == _currentIndex && allsong.Count > 1);
            _currentIndex = nextIndex;
            PlayCurrent();
        }
        public void ReplayCurrent() => PlayAt(_currentIndex);
        public void TogglePlayPause(object sender, RoutedEventArgs e)
        {
            if (mePlayer.Source == null && allsong.Count > 0)
            {
                PlayFromSelection();
                return;
            }
            var mp = mePlayer.MediaPlayer;
            if (mp == null) return;
            if (mp.CurrentState == MediaPlayerState.Playing)
            {
                mp.Pause();
                RefreshPlayButton(false);
            }
            else
            {
                mp.Play();
                RefreshPlayButton(true);
            }
        }
        public void OnVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            var mp = mePlayer.MediaPlayer;
            if (mp != null) mp.Volume = VolumeSlider.Value / 100;
        }
        public void CyclePlayMode(object sender, RoutedEventArgs e)
        {
            _playMode = (_playMode + 1) % 3;
            RefreshModeIcon();
        }
        public void RefreshModeIcon()
        {
            switch (_playMode)
            {
                case 0:   // 顺序播放
                    ModeIcon.Glyph = "\uE8EE";
                    ToolTipService.SetToolTip(btnMode, "顺序播放");
                    break;
                case 1:   // 随机播放
                    ModeIcon.Glyph = "\uE8B1";
                    ToolTipService.SetToolTip(btnMode, "随机播放");
                    break;
                case 2:   // 单曲循环
                    ModeIcon.Glyph = "\uE895";
                    ToolTipService.SetToolTip(btnMode, "单曲循环");
                    break;
            }
        }
        // ===================== 进度条 =====================
        public void OnSeekDragStarted(object sender, PointerRoutedEventArgs e) => _isSeeking = true;
        public void OnSeekDragCompleted(object sender, PointerRoutedEventArgs e)
        {
            SeekTo(SeekSlider.Value);
            _isSeeking = false;
        }
        public void OnSeekValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_isSeeking) return;        // 拖动中不跳，松手再跳
            if (_isSyncingSlider) return;   // 是定时器在同步进度，别反手 seek 回去
            SeekTo(SeekSlider.Value);
        }
        // ===================== 播放列表 =====================
        private void PlayList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (lvPlayList.SelectedItem is not Song selectedSong) return;
            int selectedIndex = allsong.IndexOf(selectedSong);
            if (selectedIndex < 0) return;
            _currentIndex = selectedIndex;
            // 已经是这首歌 → 不重复设置 Source
            if (mePlayer.Source is MediaPlaybackItem current
                && current.Source.Uri == new Uri(selectedSong.FullName, UriKind.Absolute))
            {
                return;
            }
            PlayAt(_currentIndex);
        }
        // 搜索框变化 → 防抖 250ms 再筛选（10 万条时逐字重算会明显卡）
        private async void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _searchCts?.Cancel();
            _searchCts?.Dispose();
            _searchCts = new CancellationTokenSource();
            var ct = _searchCts.Token;
            try
            {
                await Task.Delay(250, ct);
                RefreshList();
            }
            catch (OperationCanceledException)
            {
                // 又敲了一个字，这次不做了
            }
        }
    }
}
