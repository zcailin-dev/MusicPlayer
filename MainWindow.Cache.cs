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
        // ===================== 扫描 / 缓存 =====================
        public async void ScanAllDrives_Click(object sender, RoutedEventArgs e)
            => await ScanAllDrives(按创建时间排序: true);
        private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
        {
            string 路在脚下 = tbSongPath.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(路在脚下)) return;

            // EnumerateAudioFiles 已经按扩展名过滤，不用再逐个格式循环
            var 已有 = new HashSet<string>(allsong.Select(s => s.FullName), StringComparer.OrdinalIgnoreCase);
            var 新增 = EnumerateAudioFiles(路在脚下)
                .Where(已有.Add)                     // Add 返回 false 说明已经在歌单里
                .Select(p => new Song { FullName = p, Name = Path.GetFileName(p) })
                .ToList();
            if (新增.Count == 0) return;

            allsong.AddRange(新增);
            RefreshList();
            await FillDurations(新增);
            await AddToDurationIndex(新增);
            await AddToWhitelist(新增);
            await SaveCache();
        }
        /// <summary>
        /// 全盘扫描：先上屏，再补时长，最后过滤短音频并落盘。
        /// 静默 = true 时用于启动后的自动对齐：路径集合没变化就完全不碰 UI、不写盘。
        /// </summary>
        public async Task ScanAllDrives(bool 按创建时间排序 = false, bool 静默 = false)
        {
            if (isscanner) return;
            isscanner = true;
            try
            {
                // 时长索引里已有的直接用；没有的才读文件。
                // 关键：短音频也写进索引 → 下次扫盘不必再读，不会每次都被"过滤"重新触发一遍读标签
                var 新歌 = await EnumerateAllSongs();
                var 待读 = new List<Song>();
                var 未知 = new List<Song>();
                foreach (var s in 新歌)
                {
                    // 索引里有记录就用（哪怕是 0：说明这个文件读不出时长，别再反复读它）
                    if (_durationIndex.TryGetValue(s.FullName, out var 时长)) s.时长 = 时长;
                    else if (IsLikelyShort(s.FullName)) { s.时长 = 0; _durationIndex[s.FullName] = 0; }
                    else 未知.Add(s);
                }

                // 文件被挪了位置：路径查不到，就用"大小 + 文件名"认亲，认出来直接继承时长，不读标签
                if (未知.Count is > 0 and <= 5000 && _fingerprintIndex.Count > 0)
                {
                    int 认亲 = 0;
                    foreach (var s in 未知)
                    {
                        var 指纹 = GetFingerprint(s.FullName);
                        if (指纹 != null && _fingerprintIndex.TryGetValue(指纹, out var 旧时长))
                        {
                            s.时长 = 旧时长;
                            _durationIndex[s.FullName] = 旧时长;
                            认亲++;
                        }
                        else
                        {
                            待读.Add(s);
                        }
                    }
                    if (认亲 > 0) Debug.WriteLine($"扫描：{认亲} 首靠指纹认出（文件被移动/改名），免读标签");
                }
                else
                {
                    待读.AddRange(未知);
                }

                if (!静默)
                {
                    allsong = 新歌;
                    RefreshList();                       // 秒上屏，能播能点
                }

                if (待读.Count > 0)
                {
                    // 分批读 + 每批落盘：十万个文件跑一半关掉也不白跑，下次接着来
                    int 已完成 = 0;
                    foreach (var 批 in 待读.Chunk(5000))
                    {
                        await FillDurations(批.ToList());
                        foreach (var s in 批)
                        {
                            _durationIndex[s.FullName] = s.时长;
                            var 指纹 = GetFingerprint(s.FullName);
                            if (指纹 != null && s.时长 > 0) _fingerprintIndex[指纹] = s.时长;
                        }
                        await SaveDurationIndex();
                        await SaveFingerprintIndex();
                        已完成 += 批.Length;
                        if (!静默) title.Text = $"扫描中… {已完成}/{待读.Count}";
                    }

                    // 顺手把已经删掉的文件从索引里清掉，免得它无限增长
                    var 现存 = new HashSet<string>(新歌.Select(s => s.FullName), StringComparer.OrdinalIgnoreCase);
                    foreach (var 旧路径 in _durationIndex.Keys.Where(k => !现存.Contains(k)).ToList()) _durationIndex.Remove(旧路径);
                    await SaveDurationIndex();
                }

                var 结果 = 新歌
                    .Where(s => s.时长 >= _minDurationSeconds || _manualAdded.Contains(s.FullName))   // 手动加入的豁免
                    .OrderByDescending(s => 按创建时间排序 ? File.GetCreationTimeUtc(s.FullName) : s.修改时间)
                    .ToList();

                // 静默模式：磁盘和内存里的路径完全一致 → 悄悄退出，列表不动、缓存不写
                if (静默 &&
                    结果.Count == allsong.Count &&
                    new HashSet<string>(结果.Select(s => s.FullName), StringComparer.OrdinalIgnoreCase)
                        .SetEquals(allsong.Select(s => s.FullName)))
                {
                    return;
                }

                // 静默校验的安全阀：数量骤降一半以上，多半是磁盘没挂上，别把歌单清空
                if (静默 && allsong.Count > 200 && 结果.Count < allsong.Count / 2)
                {
                    Debug.WriteLine($"静默校验：结果 {结果.Count} 远少于现有 {allsong.Count}，疑似磁盘未挂载，跳过更新");
                    return;
                }

                allsong = 结果;
                RefreshList();
                FixCurrentIndex();
                await SaveCache();
                RestoreTitle();   // 把"扫描中…"换回歌名
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"扫描失败: {ex.Message}");
            }
            finally
            {
                isscanner = false;
            }
        }
        private static async Task<List<Song>> EnumerateAllSongs()
        {
            return await Task.Run(() => DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed)
                .SelectMany(drive =>
                {
                    try { return EnumerateAudioFiles(drive.Name).ToList(); }
                    catch { return Enumerable.Empty<string>(); }
                })
                .Select(path => new Song
                {
                    FullName = path,
                    Name = Path.GetFileName(path),
                    修改时间 = File.GetLastAccessTimeUtc(path)
                })
                .OrderByDescending(s => s.修改时间)
                .ToList());
        }
        /// <summary>
        /// 光看文件大小就能断定"不到一分钟"的：只针对未压缩的 wav。
        /// 60 秒哪怕按 8kHz/16bit 也要 960KB，所以小于 800KB 的 wav 一定短——
        /// 你库里 95% 的文件都是这种采样，跳过它们等于省掉 95% 的读标签。
        /// </summary>
        private static bool IsLikelyShort(string path)
        {
            if (!path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return false;
            try { return new FileInfo(path).Length < 800 * 1024; }
            catch { return false; }
        }
        private static async Task FillDurations(List<Song> 名单)
        {
            // 先拍快照再并行：后台补时长期间 UI 线程可能正在增删这个歌单，
            // 直接对 List 用 PLINQ，分区器按下标取元素会越界（ArgumentOutOfRangeException: index）。
            var 快照 = 名单.ToArray();
            // 别按逻辑核心数全开：十万个文件同时读标签会把磁盘队列打满，UI 线程抢不到 CPU；
            // 但 4 个又太保守（机械盘上 4 个随机读并不比 8 个快多少），折中 4~8
            int 并发 = Math.Clamp(Environment.ProcessorCount / 2, 4, 8);
            try
            {
                await Task.Run(() => Parallel.ForEach(快照, new ParallelOptions { MaxDegreeOfParallelism = 并发 }, s =>
                {
                    try { s.时长 = GetDuration(s.FullName); }
                    catch { /* 坏文件按 0 处理 */ }
                }));
            }
            catch (AggregateException ex)
            {
                // ForAll/ForEach 会把并行里的异常包成 AggregateException，这里兜住别让它冒到 UI
                Debug.WriteLine($"补时长出现异常：{ex.Flatten().InnerException?.Message}");
            }
        }
        private static double GetDuration(string path)
        {
            try
            {
                using var t = TagLib.File.Create(path);
                return t.Properties?.Duration.TotalSeconds ?? 0;
            }
            catch { return 0; }
        }
        /// <summary>读文件；有 gzip 魔数就解压，兼容旧版明文 JSON。</summary>
        private static async Task<byte[]> ReadBytes(string path)
        {
            var 原始 = await File.ReadAllBytesAsync(path);
            if (原始.Length > 2 && 原始[0] == 0x1F && 原始[1] == 0x8B)
            {
                await using var ms = new MemoryStream(原始);
                await using var gz = new GZipStream(ms, CompressionMode.Decompress);
                using var 解压后 = new MemoryStream();
                await gz.CopyToAsync(解压后);
                return 解压后.ToArray();
            }
            return 原始;
        }
        /// <summary>
        /// 先写临时文件、成功后再改名替换。中途失败/断电时，原文件还是完整的旧版本，
        /// 不会出现"半个 gzip 头 + 半个 JSON"这种只能删档重扫的坏缓存。
        /// </summary>
        private static async Task WriteCompressed(string path, byte[] json)
        {
            string 临时 = path + ".tmp";
            await using (var fs = File.Create(临时))
            await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            {
                await gz.WriteAsync(json);
            }
            File.Move(临时, path, overwrite: true);
        }
        private async Task SaveCache()
        {
            try
            {
                // 先在 UI 线程把歌单拍成快照，再排队写盘：写的时候列表随便改都不影响这一版
                // （十万首的明文 JSON 有 20MB，gzip 后只剩 2.5MB）
                int 版本 = ++_cacheVersion;
                var json = JsonSerializer.SerializeToUtf8Bytes(allsong);
                await _cacheLock.WaitAsync();
                try
                {
                    if (版本 != _cacheVersion) return;   // 后面已经排了更新的请求，这次跳过，省一次写盘
                    Directory.CreateDirectory(_cacheDir);
                    await WriteCompressed(_cacheFile, json);
                }
                finally
                {
                    _cacheLock.Release();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"保存缓存失败: {ex.Message}");
            }
        }
        /// <summary>读歌单缓存，返回完整清单（要不要过滤由调用方决定）。</summary>
        private async Task<List<Song>> LoadCache()
        {
            try
            {
                if (!File.Exists(_cacheFile)) return new List<Song>();
                var cached = JsonSerializer.Deserialize<List<Song>>(await ReadBytes(_cacheFile));
                return cached ?? new List<Song>();
            }
            catch
            {
                try { File.Delete(_cacheFile); } catch { /* 缓存损坏就扔掉，等扫描重建 */ }
                return new List<Song>();
            }
        }
        /// <summary>_durationIndex：路径 → 时长，包含被过滤掉的短音频，这样它们不会被反复读标签。</summary>
        private static async Task<Dictionary<string, double>> LoadDurationIndex()
        {
            var 索引 = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(_durationIndexFile)) return 索引;
                var 读到 = JsonSerializer.Deserialize<Dictionary<string, double>>(await ReadBytes(_durationIndexFile));
                if (读到 != null)
                    foreach (var kv in 读到) 索引[kv.Key] = kv.Value;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"读取时长索引失败：{ex.Message}");
            }
            return 索引;
        }
        private async Task SaveDurationIndex()
        {
            try
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(_durationIndex);
                await _durationIndexLock.WaitAsync();
                try
                {
                    Directory.CreateDirectory(_cacheDir);
                    await WriteCompressed(_durationIndexFile, json);
                }
                finally
                {
                    _durationIndexLock.Release();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"保存时长索引失败：{ex.Message}");
            }
        }
        private async Task AddToDurationIndex(List<Song> 名单)
        {
            foreach (var s in 名单)
            {
                _durationIndex[s.FullName] = s.时长;   // 0 也记：坏文件不用每次重试
                var 指纹 = GetFingerprint(s.FullName);
                if (指纹 != null && s.时长 > 0) _fingerprintIndex[指纹] = s.时长;
            }
            await SaveDurationIndex();
            await SaveFingerprintIndex();
        }
        /// <summary>文件指纹：大小 + 文件名（小写）。位置变了、文件本身没变就能对上。</summary>
        private static string? GetFingerprint(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return null;
                return $"{fi.Length}|{fi.Name.ToLowerInvariant()}";
            }
            catch { return null; }
        }
        private static async Task<Dictionary<string, double>> LoadFingerprintIndex()
        {
            var 索引 = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(_fingerprintFile)) return 索引;
                var 读到 = JsonSerializer.Deserialize<Dictionary<string, double>>(await ReadBytes(_fingerprintFile));
                if (读到 != null)
                    foreach (var kv in 读到) 索引[kv.Key] = kv.Value;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"读取指纹索引失败：{ex.Message}");
            }
            return 索引;
        }
        private async Task SaveFingerprintIndex()
        {
            try
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(_fingerprintIndex);
                await _fingerprintLock.WaitAsync();
                try
                {
                    Directory.CreateDirectory(_cacheDir);
                    await WriteCompressed(_fingerprintFile, json);
                }
                finally
                {
                    _fingerprintLock.Release();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"保存指纹索引失败：{ex.Message}");
            }
        }
        /// <summary>给当前歌单补指纹（几千次 stat，几十毫秒）：以后歌被移走就能直接认出来。</summary>
        private async Task RefreshFingerprint()
        {
            if (allsong.Count == 0) return;
            var 名单 = allsong.Where(s => s.时长 > 0).Select(s => (s.FullName, s.时长)).ToList();
            var 新增 = await Task.Run(() =>
            {
                var 结果 = new List<(string 指纹, double 时长)>();
                foreach (var (路径, 时长) in 名单)
                {
                    var 指纹 = GetFingerprint(路径);
                    if (指纹 != null && !_fingerprintIndex.ContainsKey(指纹)) 结果.Add((指纹, 时长));
                }
                return 结果;
            });
            if (新增.Count == 0) return;
            foreach (var (指纹, 时长) in 新增) _fingerprintIndex[指纹] = 时长;
            await SaveFingerprintIndex();
        }
        /// <summary>只把"手动加入且短于阈值"的歌记进白名单：长歌本来就能过过滤，不必占地方。</summary>
        private async Task AddToWhitelist(List<Song> 名单)
        {
            bool 有变化 = false;
            foreach (var s in 名单)
                if (s.时长 > 0 && s.时长 < _minDurationSeconds) 有变化 |= _manualAdded.Add(s.FullName);
            if (有变化) await SaveWhitelist();
        }
        /// <summary>用户主动移出 / 删掉的歌，从白名单里摘掉，免得扫描又带回来。</summary>
        private async Task RemoveFromWhitelist(IEnumerable<Song> 名单)
        {
            bool 有变化 = false;
            foreach (var s in 名单) 有变化 |= _manualAdded.Remove(s.FullName);
            if (有变化) await SaveWhitelist();
        }
        private static async Task<HashSet<string>> LoadWhitelist()
        {
            var 集合 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(_whitelistFile)) return 集合;
                var 列表 = JsonSerializer.Deserialize<List<string>>(await ReadBytes(_whitelistFile));
                if (列表 != null)
                    foreach (var p in 列表) 集合.Add(p);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"读取白名单失败：{ex.Message}");
            }
            return 集合;
        }
        private async Task SaveWhitelist()
        {
            try
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(_manualAdded.ToList());
                await _whitelistLock.WaitAsync();
                try
                {
                    Directory.CreateDirectory(_cacheDir);
                    await WriteCompressed(_whitelistFile, json);
                }
                finally
                {
                    _whitelistLock.Release();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"保存白名单失败：{ex.Message}");
            }
        }
        /// <summary>
        /// 按扩展名枚举音频。自己控制递归，好处是黑名单目录（C:\Windows、Program Files…）
        /// 和隐藏 / 系统 / 链接目录**根本不进去**——以前只是过滤结果，等于白遍历一遍系统盘。
        /// </summary>
        public static IEnumerable<string> EnumerateAudioFiles(string path)
        {
            var 待遍历 = new Stack<string>();
            待遍历.Push(path);
            while (待遍历.Count > 0)
            {
                string 目录 = 待遍历.Pop();
                if (_blacklistedDirs.Any(b => 目录.StartsWith(b, StringComparison.OrdinalIgnoreCase))) continue;

                string[] 文件;
                try { 文件 = Directory.GetFiles(目录); }
                catch { 文件 = Array.Empty<string>(); }
                foreach (var f in 文件)
                {
                    if (_audioExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                        yield return f;
                }

                string[] 子目录;
                try { 子目录 = Directory.GetDirectories(目录); }
                catch { 子目录 = Array.Empty<string>(); }
                foreach (var d in 子目录)
                {
                    try
                    {
                        var 属性 = File.GetAttributes(d);
                        if ((属性 & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                    }
                    catch { continue; }
                    待遍历.Push(d);
                }
            }
        }
    }
}
