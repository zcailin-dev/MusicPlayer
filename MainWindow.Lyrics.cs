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
        // ===================== 歌词 =====================
        /// <summary>读 .lrc（先 UTF-8 严格解码，失败按 GBK 再试）。</summary>
        private void LoadLyrics(string path)
        {
            try
            {
                RebuildLyricsPanel(ParseLyrics(ReadLyricsText(path)));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"加载歌词失败：{ex.Message}");
            }
        }
        /// <summary>解析 [mm:ss.xx] 时间轴；没有时间轴就返回空列表。</summary>
        private static List<(double 秒, string 文本)> ParseLyrics(IEnumerable<string> 原文行)
        {
            var 行 = new List<(double 秒, string 文本)>();
            foreach (var 原文 in 原文行)
            {
                var 匹配 = _lyricTimeRegex.Matches(原文);
                if (匹配.Count == 0) continue;
                string 内容 = _lyricTimeRegex.Replace(原文, "").Trim();
                if (内容.Length == 0) continue;
                foreach (Match m in 匹配)
                {
                    double 秒 = double.Parse(m.Groups[1].Value) * 60 + double.Parse(m.Groups[2].Value);
                    if (m.Groups[3].Success) 秒 += double.Parse("0." + m.Groups[3].Value);
                    行.Add((秒, 内容));
                }
            }
            行.Sort((a, b) => a.秒.CompareTo(b.秒));
            return 行;
        }
        private static string[] ReadLyricsText(string path)
        {
            var 字节 = File.ReadAllBytes(path);
            try { return new UTF8Encoding(false, true).GetString(字节).Split('\n'); }
            catch
            {
                try { return Encoding.GetEncoding(936).GetString(字节).Split('\n'); }
                catch { return Encoding.UTF8.GetString(字节).Split('\n'); }
            }
        }
        private void RebuildLyricsPanel(List<(double 秒, string 文本)> 行)
        {
            LyricsPanel.Children.Clear();
            歌词行.Clear();
            _currentLyricIndex = -1;
            if (行.Count == 0)
            {
                LyricsPanel.Children.Add(CreateHintText("这个歌词文件里没有时间轴"));
                return;
            }
            foreach (var (秒, 文本) in 行)
            {
                var tb = new TextBlock
                {
                    Text = 文本,
                    Foreground = _lyricsDimBrush,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 14,
                    Margin = new Thickness(0, 3, 0, 3)
                };
                LyricsPanel.Children.Add(tb);
                歌词行.Add((秒, tb));
            }
        }
        private TextBlock CreateHintText(string 文本) => new()
        {
            Text = 文本,
            Foreground = _lyricsDimBrush,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13
        };
        private void ShowNoLyrics()
        {
            LyricsPanel.Children.Clear();
            歌词行.Clear();
            _currentLyricIndex = -1;
            LyricsPanel.Children.Add(CreateHintText("ShowNoLyrics"));
            var ShowHint = CreateHintText("可以从网上找同名 .lrc 拖进来，或放到歌曲同目录");
            ShowHint.FontSize = 12;
            ShowHint.Margin = new Thickness(0, 6, 0, 0);
            LyricsPanel.Children.Add(ShowHint);
        }
        /// <summary>歌曲切进来时决定显示什么：同名 .lrc → 内嵌歌词 → "ShowNoLyrics"。</summary>
        private void TryLoadLyrics(string 音频路径)
        {
            try
            {
                var 歌词路径 = Path.ChangeExtension(音频路径, ".lrc");
                if (File.Exists(歌词路径))
                {
                    LoadLyrics(歌词路径);
                    return;
                }

                string? 内嵌 = ReadEmbeddedLyrics(音频路径);
                if (!string.IsNullOrWhiteSpace(内嵌))
                {
                    ShowEmbeddedLyrics(内嵌!);
                    return;
                }

                ShowNoLyrics();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"查找歌词失败：{ex.Message}");
            }
        }
        /// <summary>从标签里读内嵌歌词（ID3 的 USLT、FLAC / OGG 的 LYRICS 字段）。</summary>
        private static string? ReadEmbeddedLyrics(string 音频路径)
        {
            try
            {
                using var t = TagLib.File.Create(音频路径);
                var 文本 = t.Tag?.Lyrics;
                return string.IsNullOrWhiteSpace(文本) ? null : 文本;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"读取内嵌歌词失败：{ex.Message}");
                return null;
            }
        }
        /// <summary>内嵌歌词可能带时间轴，也可能只是一整段纯文本。</summary>
        private void ShowEmbeddedLyrics(string 文本)
        {
            var 行 = ParseLyrics(文本.Split('\n'));
            if (行.Count > 0)
            {
                RebuildLyricsPanel(行);
                return;
            }

            LyricsPanel.Children.Clear();
            歌词行.Clear();
            _currentLyricIndex = -1;
            var tb = CreateHintText(文本.Trim());
            tb.FontSize = 14;
            tb.Margin = new Thickness(0, 2, 0, 2);
            LyricsPanel.Children.Add(tb);
        }
        /// <summary>按播放进度高亮当前行，并把它滚到中间。</summary>
        private void SyncLyricsHighlight(double 秒)
        {
            if (歌词行.Count == 0) return;
            int 目标 = -1;
            for (int i = 0; i < 歌词行.Count; i++)
            {
                if (歌词行[i].秒 <= 秒 + 0.2) 目标 = i;
                else break;
            }
            if (目标 == _currentLyricIndex) return;
            if (_currentLyricIndex >= 0 && _currentLyricIndex < 歌词行.Count)
            {
                var 旧 = 歌词行[_currentLyricIndex].控件;
                旧.Foreground = _lyricsDimBrush;
                旧.FontSize = 14;
            }
            _currentLyricIndex = 目标;
            if (目标 < 0) return;
            var 新 = 歌词行[目标].控件;
            新.Foreground = _lyricsHighlightBrush;
            新.FontSize = 15;
            try
            {
                var 位置 = 新.TransformToVisual(LyricsPanel).TransformPoint(new Windows.Foundation.Point(0, 0));
                double 目标Y = 位置.Y - LyricsScrollViewer.ViewportHeight / 2;
                if (目标Y > 0) LyricsScrollViewer.ChangeView(null, 目标Y, null, true);
            }
            catch { /* 还没布局好就算了，下一拍再滚 */ }
        }

    }
}
