using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Yappity
{
    // Local English speech-to-text powered by Moonshine v2 streaming (MIT).
    // The native DLLs and model files are downloaded on demand into %APPDATA%\Yappity\models
    // so the main exe stays tiny (~650 KB) and uses zero extra RAM when Off.
    internal static class LocalStt
    {
        public static readonly Choice[] Models =
        {
            new Choice("", "Off (0 MB)",
                "No local model is loaded or downloaded. Yappity uses Groq in the cloud and keeps idle RAM around 2 to 3 MB."),
            new Choice("tiny", "Tiny (62 MB download, ~120 MB RAM)",
                "Fast English live words as you talk and automatic offline backup when you have no internet or Groq key."),
            new Choice("small", "Small (136 MB download, ~400 MB RAM)",
                "More accurate English live words and offline backup, using more disk space and memory."),
        };

        public static readonly Choice[] LiveModes =
        {
            new Choice("bubble", "Show in bubble",
                "Words appear inside the Yappity bubble while you talk, then the clean final text lands once you stop. English only."),
            new Choice("off", "Off",
                "Keep the bubble minimal with no live preview while you talk."),
        };

        sealed class ModelFile
        {
            public readonly string Name;
            public readonly long Size;
            public readonly string Sha256;
            public ModelFile(string name, long size, string sha256) { Name = name; Size = size; Sha256 = sha256; }
        }

        const string RuntimeUrl = "https://files.pythonhosted.org/packages/7f/07/aafde753e2819bc5dca333b45a90f3dad475a41da2c97ddd60ccc6e37479/moonshine_voice-0.1.6-py3-none-win_amd64.whl";
        const long RuntimeSize = 16616460;
        const string RuntimeSha256 = "29A54F9249D41735DB62B1F97272905CF114554F293C166F0F4F81655A4A2CFC";

        const string TinyBaseUrl = "https://download.moonshine.ai/model/tiny-streaming-en/quantized_26_11_02/";
        static readonly ModelFile[] TinyFiles =
        {
            new ModelFile("frontend.model.ort", 23392, "5662679F0E5758646D8EADE3BC4B5D9EBDA875FEB6E696C0CC5F1A08FEA2219E"),
            new ModelFile("frontend.weights.ort", 2093416, "55C91D7EFAB9F7506D7D753131CBA72145FF016BE3447319FE414A31E13F25B4"),
            new ModelFile("encoder.ort", 7675392, "617E403B2AAE48F2474E0B148BF835DEB9510BC8692EFEABFE27203959A3256E"),
            new ModelFile("adapter.ort", 1319616, "C5F9F7CC98C27A965D8E200816F7E5C07B892712BB30CF07444BBDE4FFD38199"),
            new ModelFile("cross_kv.ort", 1287504, "5F68900DA4EA20F40FBE67BBEC36399F0D47FAEDBD7198B29ABD9DC5F472EF9F"),
            new ModelFile("decoder_kv.ort", 32748720, "6564F2C9A19DE44195A53E336E07D05108F14BABAB57105D623BB68B79572D75"),
            new ModelFile("streaming_config.json", 509, "74FE5DDEBD63B17CAF59E8A3B18C17547FF7BCE1642050EDBB1C3962674F8950"),
            new ModelFile("tokenizer.bin", 249974, "6884B35FD6377D4C4D32336A0BC152F36B64D1E45B6503683CDC238250A8472D"),
        };

        const string SmallBaseUrl = "https://download.moonshine.ai/model/small-streaming-en/quantized_26_11_02/";
        static readonly ModelFile[] SmallFiles =
        {
            new ModelFile("frontend.model.ort", 26992, "4A8D5EF7E99A5E3011DBF09FFAC4176056587F2AEC20F885D606B9F55FBED408"),
            new ModelFile("frontend.weights.ort", 7769416, "5379F3DFEBE849C6CBACF84F0AA7441956F9572EFE1720D44AA267E7DFF93056"),
            new ModelFile("encoder.ort", 44148536, "F61486DC7B017CEE99196366DCC977A173F45F2F387B0B7977695D0F0565D234"),
            new ModelFile("adapter.ort", 2870320, "100D4806A3BA19B739FA9AE5C952E4D5267983090EEA4A085E08D3E0BFD6875B"),
            new ModelFile("cross_kv.ort", 5356496, "AA0ED033B7065EF744C36DCE00228C708B43F2F2410E8EC782A960105C8595F7"),
            new ModelFile("decoder_kv.ort", 82043616, "E4FAE3869851B861177B5E1619C77EC9262365B2747EC322298D11753E88B38D"),
            new ModelFile("streaming_config.json", 512, "26F02B6AFB22D60871A5EFD85C3D38E569CC0DDB6C5EB6E93D3260152AE8A47A"),
            new ModelFile("tokenizer.bin", 249974, "6884B35FD6377D4C4D32336A0BC152F36B64D1E45B6503683CDC238250A8472D"),
        };

        const int HeaderVersion = 30000;
        const uint ArchTinyStreaming = 2;
        const uint ArchSmallStreaming = 4;

        [StructLayout(LayoutKind.Sequential)]
        struct TranscriptLine
        {
            public IntPtr text;
            public IntPtr audio_data;
            public UIntPtr audio_data_count;
            public float start_time;
            public float duration;
            public ulong id;
            public sbyte is_complete;
            public sbyte is_updated;
            public sbyte is_new;
            public sbyte has_text_changed;
            public sbyte have_speakers_changed;
            public IntPtr speaker_spans;
            public ulong speaker_span_count;
            public uint last_transcription_latency_ms;
            public IntPtr words;
            public ulong word_count;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Transcript
        {
            public IntPtr lines;
            public ulong line_count;
        }

        [DllImport("moonshine.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int moonshine_load_transcriber_from_files(
            byte[] path, uint model_arch, IntPtr options, ulong options_count, int moonshine_version);

        [DllImport("moonshine.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void moonshine_free_transcriber(int handle);

        [DllImport("moonshine.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int moonshine_create_stream(int handle, uint flags);

        [DllImport("moonshine.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int moonshine_free_stream(int handle, int stream);

        [DllImport("moonshine.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int moonshine_start_stream(int handle, int stream);

        [DllImport("moonshine.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int moonshine_stop_stream(int handle, int stream);

        [DllImport("moonshine.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int moonshine_transcribe_add_audio_to_stream(
            int handle, int stream, float[] data, ulong len, int sample_rate, uint flags);

        [DllImport("moonshine.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int moonshine_transcribe_stream(
            int handle, int stream, uint flags, out IntPtr out_transcript);

        static string BundledRuntimeDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
        static string RuntimeDir { get { return Path.Combine(Store.ModelsDir, "runtime"); } }

        static string ModelDir(string id)
        {
            if (id == "tiny") return Path.Combine(Store.ModelsDir, "tiny-streaming-en");
            if (id == "small") return Path.Combine(Store.ModelsDir, "small-streaming-en");
            return null;
        }

        public static bool IsSupported(string id) { return id == "tiny" || id == "small"; }

        static bool HasRuntimeDlls(string dir)
        {
            return !string.IsNullOrEmpty(dir) &&
                File.Exists(Path.Combine(dir, "moonshine.dll")) &&
                File.Exists(Path.Combine(dir, "onnxruntime.dll"));
        }

        // Prefers DLLs bundled beside the exe (used by the Store MSIX package so no executable PE
        // files are ever downloaded at runtime); standalone builds fall back to AppData\Yappity\models\runtime.
        static string ActiveRuntimeDir()
        {
            if (HasRuntimeDlls(BundledRuntimeDir)) return BundledRuntimeDir;
            if (!StoreApp.IsPackaged && HasRuntimeDlls(RuntimeDir) &&
                (dllsLoaded || File.Exists(Path.Combine(RuntimeDir, ".ready"))))
                return RuntimeDir;
            return null;
        }

        public static event Action BusyChanged;

        public static bool IsBusy { get { return Interlocked.CompareExchange(ref activeOps, 0, 0) > 0; } }

        static void NotifyBusyChanged()
        {
            var handler = BusyChanged;
            if (handler != null) handler();
        }

        public static bool IsRuntimeReady()
        {
            return ActiveRuntimeDir() != null;
        }

        public static bool IsDeleting(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            lock (Gate) { return deletingIds.Contains(id); }
        }

        public static bool IsDownloaded(string id)
        {
            if (!IsSupported(id) || IsDeleting(id) || !IsRuntimeReady()) return false;
            string dir = ModelDir(id);
            if (!File.Exists(Path.Combine(dir, ".ready"))) return false;
            foreach (var f in id == "tiny" ? TinyFiles : SmallFiles)
                if (!File.Exists(Path.Combine(dir, f.Name))) return false;
            return true;
        }

        public static string DisplayName(string id)
        {
            if (id == "tiny") return "Moonshine Tiny";
            if (id == "small") return "Moonshine Small";
            return "Off";
        }

        public static long ModelWeightsBytes(string id)
        {
            if (!IsSupported(id)) return 0;
            long sum = 0;
            foreach (var f in id == "tiny" ? TinyFiles : SmallFiles) sum += f.Size;
            return sum;
        }

        public static long DownloadBytes(string id)
        {
            if (!IsSupported(id)) return 0;
            long rt = (IsRuntimeReady() || StoreApp.IsPackaged) ? 0 : RuntimeSize;
            return ModelWeightsBytes(id) + rt;
        }

        public static long InstalledBytes(string id)
        {
            if (!IsSupported(id)) return 0;
            long total = DirBytes(ModelDir(id));
            string other = id == "tiny" ? "small" : "tiny";
            if (!StoreApp.IsPackaged && !HasRuntimeDlls(BundledRuntimeDir) && !IsDownloaded(other))
                total += DirBytes(RuntimeDir);
            return total;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "0 MB";
            double mb = bytes / (1024.0 * 1024.0);
            return mb >= 100 ? Math.Round(mb) + " MB" : mb.ToString("0") + " MB";
        }

        static long DirBytes(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
            long sum = 0;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    try { sum += new FileInfo(f).Length; } catch (Exception) { }
            }
            catch (Exception) { }
            return sum;
        }

        // ---- Download and checksum verification ----

        static readonly HttpClient Http = CreateHttp();
        static readonly SemaphoreSlim DownloadGate = new SemaphoreSlim(1, 1);

        static HttpClient CreateHttp()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var h = new HttpClient();
            h.Timeout = TimeSpan.FromMinutes(10);
            h.DefaultRequestHeaders.UserAgent.ParseAdd("Yappity/" + App.Version);
            return h;
        }

        public static Task EnsureDownloaded(string id, Action<string, int> progress, CancellationToken ct)
        {
            return Task.Run(delegate { return EnsureDownloadedCore(id, progress, ct); }, ct);
        }

        static async Task EnsureDownloadedCore(string id, Action<string, int> progress, CancellationToken ct)
        {
            if (!IsSupported(id)) return;
            await DownloadGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(Store.ModelsDir);
                CleanupStaleTempDirs();
                bool needRuntime = !IsRuntimeReady();
                if (needRuntime && StoreApp.IsPackaged)
                    throw new InvalidOperationException("Speech runtime DLLs are missing from this Store package.");
                bool needModel = !IsDownloaded(id);
                long modelBytes = needModel ? ModelWeightsBytes(id) : 0;
                long rtBytes = needRuntime ? RuntimeSize : 0;
                long totalBytes = modelBytes + rtBytes;

                if (needRuntime)
                {
                    await DownloadRuntime(delegate(string msg, long got, long total)
                    {
                        int pct = totalBytes > 0 ? PercentInt(got, totalBytes) : PercentInt(got, total);
                        if (progress != null) progress(msg, pct);
                    }, ct).ConfigureAwait(false);
                }
                if (needModel)
                {
                    await DownloadModel(id, delegate(string msg, long got, long total)
                    {
                        int pct = totalBytes > 0 ? PercentInt(rtBytes + got, totalBytes) : PercentInt(got, total);
                        if (progress != null) progress(msg, pct);
                    }, ct).ConfigureAwait(false);
                }
            }
            finally { DownloadGate.Release(); }
        }

        public static void CleanupUnusedRuntimeOnStartup()
        {
            CleanupStaleTempDirs();
            if (!IsDownloaded("tiny") && !IsDownloaded("small") && Directory.Exists(RuntimeDir))
                DeleteDir(RuntimeDir);
        }

        static void CleanupStaleTempDirs()
        {
            try
            {
                foreach (string d in Directory.GetDirectories(Store.ModelsDir))
                {
                    string name = Path.GetFileName(d);
                    if (name.Contains(".tmp.") || name.Contains(".bak.") || name.EndsWith(".tmp", StringComparison.Ordinal))
                        DeleteDir(d);
                }
            }
            catch (Exception) { }
        }

        static async Task DownloadRuntime(Action<string, long, long> progress, CancellationToken ct)
        {
            string tmp = RuntimeDir + ".tmp." + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(tmp);
            string whl = Path.Combine(tmp, "moonshine.whl");
            try
            {
                await DownloadAndVerify(RuntimeUrl, whl, RuntimeSize, RuntimeSha256,
                    delegate(long got, long total)
                    {
                        if (progress != null) progress("Downloading speech runtime... " + Percent(got, total), got, total);
                    }, ct);

                if (progress != null) progress("Unpacking speech runtime...", RuntimeSize, RuntimeSize);
                await Task.Run(delegate
                {
                    using (var z = ZipFile.OpenRead(whl))
                    {
                        foreach (var e in z.Entries)
                        {
                            if (e.FullName == "moonshine_voice/moonshine.dll" || e.FullName == "moonshine_voice/onnxruntime.dll")
                                e.ExtractToFile(Path.Combine(tmp, Path.GetFileName(e.FullName)), true);
                        }
                    }
                    try { File.Delete(whl); } catch (Exception) { }
                    if (!File.Exists(Path.Combine(tmp, "moonshine.dll")) || !File.Exists(Path.Combine(tmp, "onnxruntime.dll")))
                        throw new InvalidOperationException("The runtime archive was missing Moonshine DLLs.");
                    File.WriteAllText(Path.Combine(tmp, ".ready"), "0.1.6");
                    ReplaceDir(tmp, RuntimeDir);
                }, ct);
            }
            catch (Exception)
            {
                DeleteDir(tmp);
                throw;
            }
        }

        static async Task DownloadModel(string id, Action<string, long, long> progress, CancellationToken ct)
        {
            string baseUrl = id == "tiny" ? TinyBaseUrl : SmallBaseUrl;
            ModelFile[] files = id == "tiny" ? TinyFiles : SmallFiles;
            string dest = ModelDir(id);
            string tmp = dest + ".tmp." + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(tmp);

            long totalAll = 0;
            foreach (var f in files) totalAll += f.Size;
            long doneAll = 0;

            try
            {
                for (int i = 0; i < files.Length; i++)
                {
                    ModelFile f = files[i];
                    long doneBefore = doneAll;
                    int index = i + 1;
                    await DownloadAndVerify(baseUrl + f.Name, Path.Combine(tmp, f.Name), f.Size, f.Sha256,
                        delegate(long got, long total)
                        {
                            if (progress != null)
                            {
                                long cur = doneBefore + got;
                                progress("Downloading " + DisplayName(id) + " (" + index + "/" + files.Length + ")... " + Percent(cur, totalAll), cur, totalAll);
                            }
                        }, ct);
                    doneAll += f.Size;
                }
                File.WriteAllText(Path.Combine(tmp, ".ready"), "1");
                ReplaceDir(tmp, dest);
            }
            catch (Exception)
            {
                DeleteDir(tmp);
                throw;
            }
        }

        static async Task DownloadAndVerify(string url, string destPath, long expectedSize, string expectedSha256,
            Action<long, long> progress, CancellationToken ct)
        {
            using (var res = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                res.EnsureSuccessStatusCode();
                long total = res.Content.Headers.ContentLength ?? expectedSize;
                byte[] buf = new byte[65536];
                long got = 0;
                long lastReport = -1;
                using (var src = await res.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var dst = File.Create(destPath))
                using (var sha = SHA256.Create())
                {
                    int n;
                    while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                        sha.TransformBlock(buf, 0, n, null, 0);
                        got += n;
                        if (progress != null && (got - lastReport >= 262144 || got == total))
                        {
                            lastReport = got;
                            progress(got, total);
                        }
                    }
                    sha.TransformFinalBlock(buf, 0, 0);
                    if (expectedSize > 0 && got != expectedSize)
                        throw new InvalidOperationException("Downloaded file size did not match (" + Path.GetFileName(destPath) + ").");
                    string hash = BitConverter.ToString(sha.Hash).Replace("-", "");
                    if (!string.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Checksum check failed for " + Path.GetFileName(destPath) + ".");
                }
            }
        }

        static int PercentInt(long got, long total)
        {
            if (total <= 0) return 0;
            return (int)Math.Min(100, Math.Max(0, (got * 100) / total));
        }

        static string Percent(long got, long total)
        {
            if (total <= 0) return "";
            return PercentInt(got, total) + "%";
        }

        public static long DeleteModel(string id)
        {
            string dir = ModelDir(id);
            lock (Gate)
            {
                if (IsBusy || deletingIds.Contains(id))
                    throw new InvalidOperationException("Finish recording before removing a local model.");
                deletingIds.Add(id);
                if (loadedId == id)
                {
                    pendingUnload = false;
                    UnloadLocked();
                }
            }
            NotifyBusyChanged();
            try
            {
                long freed = DirBytes(dir);
                if (dir != null) DeleteDir(dir);
                if (!IsDownloaded("tiny") && !IsDownloaded("small") && !HasRuntimeDlls(BundledRuntimeDir))
                {
                    if (!dllsLoaded)
                    {
                        freed += DirBytes(RuntimeDir);
                        DeleteDir(RuntimeDir);
                    }
                    // If DLLs are already loaded in this process, keep RuntimeDir + .ready intact so
                    // same-session reinstalls succeed without touching locked files; CleanupUnusedRuntimeOnStartup deletes it on next launch.
                }
                return freed;
            }
            finally
            {
                lock (Gate) { deletingIds.Remove(id); }
                NotifyBusyChanged();
            }
        }

        static void ReplaceDir(string tmp, string dest)
        {
            string backup = null;
            if (Directory.Exists(dest))
            {
                backup = dest + ".bak." + Guid.NewGuid().ToString("N");
                Directory.Move(dest, backup);
            }
            try
            {
                Directory.Move(tmp, dest);
            }
            catch (Exception)
            {
                if (backup != null && !Directory.Exists(dest) && Directory.Exists(backup))
                    try { Directory.Move(backup, dest); } catch (Exception) { }
                throw;
            }
            if (backup != null) DeleteDir(backup);
        }

        static void DeleteDir(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (Exception) { }
        }

        // ---- Native transcriber management ----

        static readonly object Gate = new object();
        static readonly HashSet<string> deletingIds = new HashSet<string>();
        static int activeOps;
        static bool pendingUnload;
        static bool dllsLoaded;
        static int transcriber = -1;
        static string loadedId;
        public static string LastError { get; private set; }

        static void EnsureDlls()
        {
            if (dllsLoaded) return;
            string dir = ActiveRuntimeDir();
            if (dir == null)
                throw new InvalidOperationException("Speech runtime DLLs are not ready.");
            Native.SetDllDirectory(dir);
            IntPtr ort = Native.LoadLibrary(Path.Combine(dir, "onnxruntime.dll"));
            if (ort == IntPtr.Zero)
                throw new InvalidOperationException("Could not load onnxruntime.dll (error " + Marshal.GetLastWin32Error() + ").");
            IntPtr ms = Native.LoadLibrary(Path.Combine(dir, "moonshine.dll"));
            if (ms == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                Native.FreeLibrary(ort);
                throw new InvalidOperationException("Could not load moonshine.dll (error " + err + ").");
            }
            dllsLoaded = true;
        }

        public static bool EnsureLoaded(string id)
        {
            if (IsDeleting(id) || !IsDownloaded(id))
            {
                LastError = DisplayName(id) + " isn't downloaded yet.";
                return false;
            }
            Interlocked.Increment(ref activeOps);
            NotifyBusyChanged();
            try
            {
                lock (Gate)
                {
                    if (deletingIds.Contains(id) || !IsDownloadedLocked(id))
                    {
                        LastError = DisplayName(id) + " isn't downloaded yet.";
                        return false;
                    }
                    if (transcriber >= 0 && loadedId == id) return true;
                    pendingUnload = false;
                    UnloadLocked();
                    try
                    {
                        EnsureDlls();
                        byte[] pathBytes = Encoding.UTF8.GetBytes(ModelDir(id) + "\0");
                        uint arch = id == "small" ? ArchSmallStreaming : ArchTinyStreaming;
                        int h = moonshine_load_transcriber_from_files(pathBytes, arch, IntPtr.Zero, 0, HeaderVersion);
                        if (h < 0)
                        {
                            LastError = "Moonshine failed to load " + id + " (error " + h + ").";
                            Store.Log(LastError);
                            return false;
                        }
                        transcriber = h;
                        loadedId = id;
                        LastError = null;
                        return true;
                    }
                    catch (Exception e)
                    {
                        LastError = e.Message;
                        Store.Log("Moonshine load failed: " + e.Message);
                        return false;
                    }
                }
            }
            finally
            {
                lock (Gate) { EndOpLocked(); }
                NotifyBusyChanged();
            }
        }

        // Tracks activeOps before spawning background load so UI controls stay disabled without blocking on lock(Gate).
        public static Task WarmUpAsync(string id, Func<bool> stillWanted)
        {
            Interlocked.Increment(ref activeOps);
            NotifyBusyChanged();
            return Task.Run(delegate
            {
                try
                {
                    if (stillWanted != null && !stillWanted()) return;
                    CancelPendingUnload();
                    if (IsDownloaded(id)) EnsureLoaded(id);
                }
                finally
                {
                    lock (Gate) { EndOpLocked(); }
                    NotifyBusyChanged();
                }
            });
        }

        public static void CancelPendingUnload()
        {
            lock (Gate) { pendingUnload = false; }
        }

        public static void Unload() { Unload(false); }

        public static void Unload(bool force)
        {
            lock (Gate)
            {
                if (!force && IsBusy)
                {
                    pendingUnload = true;
                    return;
                }
                pendingUnload = false;
                UnloadLocked();
            }
        }

        public static void UnloadIf(string id)
        {
            lock (Gate)
            {
                if (IsBusy)
                {
                    if (loadedId == id) pendingUnload = true;
                    return;
                }
                if (loadedId == id)
                {
                    pendingUnload = false;
                    UnloadLocked();
                }
            }
        }

        static void EndOpLocked()
        {
            if (Interlocked.Decrement(ref activeOps) == 0 && pendingUnload)
            {
                pendingUnload = false;
                UnloadLocked();
            }
        }

        static bool IsDownloadedLocked(string id)
        {
            if (!IsSupported(id) || deletingIds.Contains(id) || !IsRuntimeReady()) return false;
            string dir = ModelDir(id);
            if (!File.Exists(Path.Combine(dir, ".ready"))) return false;
            foreach (var f in id == "tiny" ? TinyFiles : SmallFiles)
                if (!File.Exists(Path.Combine(dir, f.Name))) return false;
            return true;
        }

        static void UnloadLocked()
        {
            if (transcriber >= 0)
            {
                try { moonshine_free_transcriber(transcriber); } catch (Exception) { }
                transcriber = -1;
                loadedId = null;
            }
        }

        public static string TranscribeWav(string id, byte[] wav)
        {
            if (wav == null || wav.Length <= 44) return "";
            Interlocked.Increment(ref activeOps);
            NotifyBusyChanged();
            try
            {
                if (!EnsureLoaded(id))
                    throw new InvalidOperationException(LastError ?? "Could not load Moonshine.");
                lock (Gate)
                {
                    if (transcriber < 0)
                        throw new InvalidOperationException(LastError ?? "Moonshine isn't loaded.");
                    int st = moonshine_create_stream(transcriber, 0);
                    if (st < 0)
                        throw new InvalidOperationException("Moonshine could not start stream (error " + st + ").");
                    try
                    {
                        int rc = moonshine_start_stream(transcriber, st);
                        if (rc != 0) throw new InvalidOperationException("Moonshine stream start failed (error " + rc + ").");
                        int samples = (wav.Length - 44) / 2;
                        float[] f = new float[samples];
                        float peak = 0;
                        for (int i = 0; i < samples; i++)
                        {
                            float v = BitConverter.ToInt16(wav, 44 + i * 2) / 32768f;
                            float a = v < 0 ? -v : v;
                            if (a > peak) peak = a;
                            f[i] = v;
                        }
                        // Gently lift quiet mic recordings so Moonshine's VAD catches soft speech.
                        if (peak > 0.002f && peak < 0.25f)
                        {
                            float gain = Math.Min(10f, 0.35f / peak);
                            for (int i = 0; i < samples; i++)
                                f[i] = ClampSample(f[i] * gain);
                        }
                        rc = moonshine_transcribe_add_audio_to_stream(transcriber, st, f, (ulong)samples, Recorder.SampleRate, 0);
                        if (rc != 0) throw new InvalidOperationException("Moonshine audio feed failed (error " + rc + ").");
                        rc = moonshine_stop_stream(transcriber, st);
                        if (rc != 0) throw new InvalidOperationException("Moonshine stream stop failed (error " + rc + ").");
                        IntPtr tp;
                        rc = moonshine_transcribe_stream(transcriber, st, 0, out tp);
                        if (rc != 0) throw new InvalidOperationException("Moonshine transcription failed (error " + rc + ").");
                        return ReadTranscript(tp);
                    }
                    finally { moonshine_free_stream(transcriber, st); }
                }
            }
            finally
            {
                lock (Gate) { EndOpLocked(); }
                NotifyBusyChanged();
            }
        }

        static float ClampSample(float v)
        {
            if (v > 0.98f) return 0.98f;
            if (v < -0.98f) return -0.98f;
            return v;
        }

        // ---- Live streaming session ----

        public static StreamSession StartSession(string id, Action<string, string> onPartial, Action<string> onStatus, Action<string> onError)
        {
            lock (Gate)
            {
                if (!IsDownloadedLocked(id)) return null;
                Interlocked.Increment(ref activeOps);
            }
            NotifyBusyChanged();
            return new StreamSession(id, onPartial, onStatus, onError);
        }

        internal sealed class StreamSession
        {
            readonly string modelId;
            readonly Action<string, string> onPartial;
            readonly Action<string> onStatus;
            readonly Action<string> onError;
            readonly object qLock = new object();
            readonly Queue<float[]> pending = new Queue<float[]>();
            readonly AutoResetEvent wake = new AutoResetEvent(false);
            readonly Thread worker;
            volatile bool stopping;
            volatile bool cancelled;
            string latestCommitted = "";
            string latestTentative = "";
            string latest = "";
            float envRms = 0.020f;
            public string Error { get; private set; }

            public StreamSession(string id, Action<string, string> onPartial, Action<string> onStatus, Action<string> onError)
            {
                modelId = id;
                this.onPartial = onPartial;
                this.onStatus = onStatus;
                this.onError = onError;
                worker = new Thread(Run);
                worker.IsBackground = true;
                worker.Name = "Yappity Moonshine";
                worker.Start();
            }

            // Called from the recorder thread; never blocks on inference.
            public void PushPcm(byte[] pcm)
            {
                if (stopping || pcm == null || pcm.Length < 2) return;
                int n = pcm.Length / 2;
                var f = new float[n];
                double sq = 0;
                for (int i = 0; i < n; i++)
                {
                    float v = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8)) / 32768f;
                    sq += v * v;
                    f[i] = v;
                }
                // Slow RMS leveling capped at 3x: keeps quiet voices clear without pumping background music/noise up to VAD saturation.
                float rms = (float)Math.Sqrt(sq / n);
                if (rms > 0.006f)
                    envRms = rms > envRms ? (envRms * 0.85f + rms * 0.15f) : (envRms * 0.985f + rms * 0.015f);
                float gain = Math.Min(3.0f, Math.Max(1.0f, 0.055f / Math.Max(0.015f, envRms)));
                if (gain > 1.01f)
                {
                    for (int i = 0; i < n; i++)
                        f[i] = ClampSample(f[i] * gain);
                }
                lock (qLock) { pending.Enqueue(f); }
                wake.Set();
            }

            public Task<string> FinishAsync(bool cancel)
            {
                cancelled = cancel;
                stopping = true;
                wake.Set();
                return Task.Run(delegate
                {
                    worker.Join();
                    wake.Dispose();
                    return latest;
                });
            }

            void Run()
            {
                int handle = -1;
                int stream = -1;
                try
                {
                    bool cold = loadedId != modelId || transcriber < 0;
                    if (cold && onStatus != null) onStatus("Loading " + DisplayName(modelId) + "...");
                    if (!EnsureLoaded(modelId))
                    {
                        Error = LastError ?? "Could not load Moonshine.";
                        if (onError != null) onError(Error);
                        return;
                    }
                    lock (Gate)
                    {
                        handle = transcriber;
                        if (handle >= 0) stream = moonshine_create_stream(handle, 0);
                        if (stream >= 0 && moonshine_start_stream(handle, stream) != 0)
                        {
                            moonshine_free_stream(handle, stream);
                            stream = -1;
                        }
                    }
                    if (stream < 0)
                    {
                        Error = "Moonshine stream could not start.";
                        Store.Log(Error);
                        if (onError != null) onError(Error);
                        return;
                    }
                    if (cold && onStatus != null) onStatus("");

                    var sw = Stopwatch.StartNew();
                    bool addedSinceTranscribe = false;
                    bool firstPartialPending = cold;
                    while (!stopping)
                    {
                        wake.WaitOne(160);
                        if (cancelled) break;
                        if (Drain(handle, stream)) addedSinceTranscribe = true;
                        if (addedSinceTranscribe && (firstPartialPending || sw.ElapsedMilliseconds >= 260))
                        {
                            firstPartialPending = false;
                            addedSinceTranscribe = false;
                            sw.Restart();
                            UpdatePartial(handle, stream);
                        }
                    }

                    if (!cancelled)
                    {
                        Drain(handle, stream);
                        lock (Gate)
                        {
                            if (transcriber == handle)
                            {
                                moonshine_stop_stream(handle, stream);
                                IntPtr tp;
                                if (moonshine_transcribe_stream(handle, stream, 0, out tp) == 0)
                                    latest = ReadTranscript(tp);
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    Error = e.Message;
                    Store.Log("Moonshine stream error: " + e.Message);
                    if (onError != null) onError(Error);
                }
                finally
                {
                    lock (Gate)
                    {
                        if (stream >= 0 && transcriber == handle)
                            try { moonshine_free_stream(handle, stream); } catch (Exception) { }
                        EndOpLocked();
                    }
                    NotifyBusyChanged();
                }
            }

            bool Drain(int handle, int stream)
            {
                bool any = false;
                while (true)
                {
                    float[] chunk;
                    lock (qLock)
                    {
                        if (pending.Count == 0) break;
                        chunk = pending.Dequeue();
                    }
                    lock (Gate)
                    {
                        if (transcriber == handle)
                            moonshine_transcribe_add_audio_to_stream(handle, stream, chunk, (ulong)chunk.Length, Recorder.SampleRate, 0);
                    }
                    any = true;
                }
                return any;
            }

            void UpdatePartial(int handle, int stream)
            {
                string committed = null, tentative = null;
                lock (Gate)
                {
                    if (transcriber != handle) return;
                    IntPtr tp;
                    if (moonshine_transcribe_stream(handle, stream, 0, out tp) == 0)
                        ReadTranscriptSplit(tp, out committed, out tentative);
                }
                if (committed != null && (committed != latestCommitted || tentative != latestTentative))
                {
                    latestCommitted = committed;
                    latestTentative = tentative;
                    latest = JoinParts(committed, tentative);
                    if (onPartial != null) onPartial(committed, tentative);
                }
            }
        }

        static string JoinParts(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b ?? "";
            if (string.IsNullOrEmpty(b)) return a;
            return a + " " + b;
        }

        static string ReadTranscript(IntPtr tp)
        {
            string committed, tentative;
            ReadTranscriptSplit(tp, out committed, out tentative);
            return JoinParts(committed, tentative);
        }

        static void ReadTranscriptSplit(IntPtr tp, out string committed, out string tentative)
        {
            committed = "";
            tentative = "";
            if (tp == IntPtr.Zero) return;
            var t = (Transcript)Marshal.PtrToStructure(tp, typeof(Transcript));
            if (t.lines == IntPtr.Zero || t.line_count == 0) return;
            var comp = new StringBuilder();
            var tent = new StringBuilder();
            int lineSize = Marshal.SizeOf(typeof(TranscriptLine));
            for (ulong i = 0; i < t.line_count; i++)
            {
                var line = (TranscriptLine)Marshal.PtrToStructure(new IntPtr(t.lines.ToInt64() + (long)i * lineSize), typeof(TranscriptLine));
                string s = Utf8(line.text).Trim();
                if (s.Length == 0) continue;
                var target = line.is_complete != 0 ? comp : tent;
                if (target.Length > 0) target.Append(" ");
                target.Append(s);
            }
            committed = comp.ToString();
            tentative = tent.ToString();
        }

        static string Utf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int len = 0;
            while (Marshal.ReadByte(p, len) != 0) len++;
            if (len == 0) return "";
            byte[] b = new byte[len];
            Marshal.Copy(p, b, 0, len);
            return Encoding.UTF8.GetString(b);
        }
    }
}
