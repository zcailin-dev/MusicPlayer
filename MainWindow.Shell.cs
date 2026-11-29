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
        // ===================== 碟片 / 歌词 双页切换 =====================
        private int _currentPage;   // 0 = 碟片，1 = 歌词
        private ElementTheme _currentTheme = ElementTheme.Dark;
        // 代码里画的那些颜色（歌词、指示点）不经过 ThemeResource，得自己跟着主题变
        private Brush _lyricsHighlightBrush => new SolidColorBrush(_currentTheme == ElementTheme.Light ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White);
        private Brush _lyricsDimBrush => new SolidColorBrush(_currentTheme == ElementTheme.Light ? Microsoft.UI.Colors.DimGray : Microsoft.UI.Colors.Gray);

        private void UpdatePageDots()
        {
            var 亮 = _currentTheme == ElementTheme.Light ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
            var 暗 = _currentTheme == ElementTheme.Light
                ? Windows.UI.Color.FromArgb(0x55, 0x00, 0x00, 0x00)
                : Windows.UI.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
            DotDisc.Fill = new SolidColorBrush(_currentPage == 0 ? 亮 : 暗);
            DotLyrics.Fill = new SolidColorBrush(_currentPage == 1 ? 亮 : 暗);
        }

        private void PageViewport_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 裁剪视口：滑出屏幕的那一页不该露出来
            PageViewport.Clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
            };
            ArrangePages(false);
        }

        /// <summary>把两页摆到"_currentPage"对应的位置。动画用 280ms EaseOut 平移。</summary>
        private void ArrangePages(bool 动画)
        {
            double 宽 = PageViewport.ActualWidth;
            if (宽 <= 0) return;
            double 碟片目标 = _currentPage == 0 ? 0 : -宽;
            double 歌词目标 = _currentPage == 0 ? 宽 : 0;

            if (!动画)
            {
                DiscTranslate.X = 碟片目标;
                LyricsTranslate.X = 歌词目标;
                return;
            }

            var sb = new Storyboard();
            sb.Children.Add(SlideAnimation(DiscTranslate, 碟片目标));
            sb.Children.Add(SlideAnimation(LyricsTranslate, 歌词目标));
            sb.Begin();
        }

        private static DoubleAnimation SlideAnimation(TranslateTransform 目标, double 到)
        {
            var a = new DoubleAnimation
            {
                To = 到,
                Duration = new Duration(TimeSpan.FromMilliseconds(280)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(a, 目标);
            Storyboard.SetTargetProperty(a, "X");
            return a;
        }

        /// <summary>切到指定页；已经在歌词页时再点一次 → 回碟片。</summary>
        private void SwitchPage(int 目标)
        {
            if (目标 == _currentPage)
            {
                if (目标 == 0) return;
                目标 = 0;
            }
            _currentPage = 目标;
            UpdatePageDots();
            ArrangePages(true);
        }

        private void Disc_Tapped(object sender, TappedRoutedEventArgs e) => SwitchPage(0);
        private void Lyrics_Tapped(object sender, TappedRoutedEventArgs e) => SwitchPage(1);

        // ===================== 主题切换 =====================
        private void ToggleTheme_Click(object sender, RoutedEventArgs e)
            => ApplyTheme(_currentTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light);

        /// <summary>切主题：根元素 RequestedTheme 一变，XAML 里所有 {ThemeResource} 自动重解析。</summary>
        private void ApplyTheme(ElementTheme 主题)
        {
            _currentTheme = 主题;
            if (Content is FrameworkElement 根) 根.RequestedTheme = 主题;
            ThemeButton.Content = 主题 == ElementTheme.Light ? "☀" : "🌙";

            // 代码里画的部分要手动重刷
            UpdatePageDots();
            RepaintLyricColors();

            try
            {
                Windows.Storage.ApplicationData.Current.LocalSettings.Values["主题"] =
                    主题 == ElementTheme.Light ? "Light" : "Dark";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"保存主题失败：{ex.Message}");
            }
        }

        private void LoadTheme()
        {
            try
            {
                var 存 = Windows.Storage.ApplicationData.Current.LocalSettings.Values["主题"] as string;
                ApplyTheme(存 == "Light" ? ElementTheme.Light : ElementTheme.Dark);
            }
            catch
            {
                ApplyTheme(ElementTheme.Dark);
            }
        }

        /// <summary>主题变了以后，把已经显示出来的歌词行重新上色。</summary>
        private void RepaintLyricColors()
        {
            if (歌词行.Count == 0) return;
            for (int i = 0; i < 歌词行.Count; i++)
                歌词行[i].控件.Foreground = i == _currentLyricIndex ? _lyricsHighlightBrush : _lyricsDimBrush;
        }

    }
}
