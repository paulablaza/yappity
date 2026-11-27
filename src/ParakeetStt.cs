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
    // Local English push-to-talk speech-to-text powered by NVIDIA Parakeet TDT-CTC 110M int8 via sherpa-onnx (v2.0.3).
    // Runs inside a lightweight child process (`Yappity.exe --parakeet-worker`) so:
    //  1) its onnxruntime.dll never collides with Moonshine's onnxruntime.dll,
    //  2) unloading returns 100% of model RAM to Windows immediately, and
    //  3) any native failure is isolated so Yappity can cleanly fall back to Groq.
    internal static class ParakeetStt
    {
        public const string ModelId = "parakeet-tdt-ctc-110m";
        public const string DisplayTitle = "Parakeet (local, English)";

        const string RuntimeUrl = "https://api.nuget.org/v3-flatcontainer/org.k2fsa.sherpa.onnx.runtime.win-x64/2.0.3/org.k2fsa.sherpa.onnx.runtime.win-x64.2.0.3.nupkg";
        const long RuntimeSize = 8691737;
        const string RuntimeSha256 = "81700A55C167E09500EE0F528BFC333E97F052FAFFE58BC8BE78779AD90DC3CF";

        const string ModelUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet_tdt_ctc_110m-en-36000-int8.tar.bz2";
        const long ModelArchiveSize = 104337827;
        const string ModelArchiveSha256 = "17F945007B52CCD8B7200FFC7C5652E9E8E961DFDF479CEFCABD06CF5703630B";

        static string BundledRuntimeDir { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sherpa"); } }
        static string RuntimeDir { get { return Path.Combine(Store.ModelsDir, "sherpa-runtime"); } }
        static string ModelDir { get { return Path.Combine(Store.ModelsDir, "parakeet-tdt-ctc-110m-int8"); } }

        public static event Action BusyChanged;

        static readonly object Gate = new object();
        static readonly SemaphoreSlim DownloadGate = new SemaphoreSlim(1, 1);
        static readonly HttpClient Http = CreateHttp();
        static int activeOps;
        static bool deleting;
        static Process workerProc;
        static StreamWriter workerIn;
        static StreamReader workerOut;
        public static string LastError { get; private set; }

        public static bool IsBusy { get { return Interlocked.CompareExchange(ref activeOps, 0, 0) > 0 || deleting; } }

        static void NotifyBusyChanged()
        {
            var h = BusyChanged;
            if (h != null) h();
        }

        static HttpClient CreateHttp()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var h = new HttpClient();
            h.Timeout = TimeSpan.FromMinutes(15);
            h.DefaultRequestHeaders.UserAgent.ParseAdd("Yappity/" + App.Version);
            return h;
        }

        static bool HasRuntimeDlls(string dir)
        {
            return !string.IsNullOrEmpty(dir) &&
                File.Exists(Path.Combine(dir, "sherpa-onnx-c-api.dll")) &&
                File.Exists(Path.Combine(dir, "onnxruntime.dll"));
        }

        static string ActiveRuntimeDir()
        {
            if (HasRuntimeDlls(BundledRuntimeDir)) return BundledRuntimeDir;
            if (!StoreApp.IsPackaged && HasRuntimeDlls(RuntimeDir) && File.Exists(Path.Combine(RuntimeDir, ".ready")))
                return RuntimeDir;
            return null;
        }

        public static bool IsRuntimeReady() { return ActiveRuntimeDir() != null; }

        public static bool IsDownloaded()
        {
            if (deleting || !IsRuntimeReady()) return false;
            return File.Exists(Path.Combine(ModelDir, ".ready")) &&
                File.Exists(Path.Combine(ModelDir, "model.int8.onnx")) &&
                File.Exists(Path.Combine(ModelDir, "tokens.txt"));
        }

        public static long DownloadBytes()
        {
            long total = 0;
            if (!IsRuntimeReady() && !StoreApp.IsPackaged) total += RuntimeSize;
            if (!File.Exists(Path.Combine(ModelDir, ".ready")) || !File.Exists(Path.Combine(ModelDir, "model.int8.onnx")))
                total += ModelArchiveSize;
            return total > 0 ? total : (RuntimeSize + ModelArchiveSize);
        }

        public static long InstalledBytes()
        {
            long total = DirBytes(ModelDir);
            if (!StoreApp.IsPackaged && !HasRuntimeDlls(BundledRuntimeDir))
                total += DirBytes(RuntimeDir);
            return total;
        }

        static long DirBytes(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
            long sum = 0;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly))
                    try { sum += new FileInfo(f).Length; } catch (Exception) { }
            }
            catch (Exception) { }
            return sum;
        }

        // ---- Download and verification ----

        // Always offload onto a background thread immediately so directory cleanup and
        // .NET Framework HttpClient proxy/DNS setup never stall the UI thread.
        public static Task EnsureDownloaded(Action<string, int> progress, CancellationToken ct)
        {
            return Task.Run(delegate { return EnsureDownloadedCore(progress, ct); }, ct);
        }

        static async Task EnsureDownloadedCore(Action<string, int> progress, CancellationToken ct)
        {
            await DownloadGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!Environment.Is64BitProcess)
                    throw new InvalidOperationException("Parakeet requires 64-bit Windows.");
                Directory.CreateDirectory(Store.ModelsDir);
                CleanupStaleTempDirs();
                bool needRuntime = !IsRuntimeReady();
                if (needRuntime && StoreApp.IsPackaged)
                    throw new InvalidOperationException("Parakeet runtime DLLs are missing from this Store package.");
                bool needModel = !File.Exists(Path.Combine(ModelDir, ".ready")) ||
                    !File.Exists(Path.Combine(ModelDir, "model.int8.onnx")) ||
                    !File.Exists(Path.Combine(ModelDir, "tokens.txt"));

                long rtBytes = needRuntime ? RuntimeSize : 0;
                long modelBytes = needModel ? ModelArchiveSize : 0;
                long totalBytes = rtBytes + modelBytes;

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
                    await DownloadModel(delegate(string msg, long got, long total)
                    {
                        int pct = totalBytes > 0 ? PercentInt(rtBytes + got, totalBytes) : PercentInt(got, total);
                        if (progress != null) progress(msg, pct);
                    }, ct).ConfigureAwait(false);
                }
            }
            finally { DownloadGate.Release(); }
        }

        static async Task DownloadRuntime(Action<string, long, long> progress, CancellationToken ct)
        {
            string tmp = RuntimeDir + ".tmp." + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(tmp);
            string pkg = Path.Combine(tmp, "sherpa-runtime.nupkg");
            try
            {
                await DownloadAndVerify(RuntimeUrl, pkg, RuntimeSize, RuntimeSha256,
                    delegate(long got, long total)
                    {
                        if (progress != null) progress("Downloading Parakeet runtime... " + Percent(got, total), got, total);
                    }, ct).ConfigureAwait(false);

                if (progress != null) progress("Unpacking Parakeet runtime...", RuntimeSize, RuntimeSize);
                await Task.Run(delegate
                {
                    using (var z = ZipFile.OpenRead(pkg))
                    {
                        foreach (var e in z.Entries)
                        {
                            string norm = e.FullName.Replace('\\', '/');
                            if (norm.Equals("runtimes/win-x64/native/sherpa-onnx-c-api.dll", StringComparison.OrdinalIgnoreCase) ||
                                norm.Equals("runtimes/win-x64/native/onnxruntime.dll", StringComparison.OrdinalIgnoreCase))
                            {
                                e.ExtractToFile(Path.Combine(tmp, Path.GetFileName(norm)), true);
                            }
                        }
                    }
                    try { File.Delete(pkg); } catch (Exception) { }
                    if (!HasRuntimeDlls(tmp))
                        throw new InvalidOperationException("The sherpa-onnx runtime package was missing required DLLs.");
                    File.WriteAllText(Path.Combine(tmp, ".ready"), "2.0.3");
                    UnloadForce();
                    ReplaceDir(tmp, RuntimeDir);
                }, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                DeleteDir(tmp);
                throw;
            }
        }

        static async Task DownloadModel(Action<string, long, long> progress, CancellationToken ct)
        {
            string tmp = ModelDir + ".tmp." + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(tmp);
            string archive = Path.Combine(tmp, "parakeet.tar.bz2");
            try
            {
                await DownloadAndVerify(ModelUrl, archive, ModelArchiveSize, ModelArchiveSha256,
                    delegate(long got, long total)
                    {
                        if (progress != null)
                            progress("Downloading Parakeet (" + LocalStt.FormatSize(ModelArchiveSize) + ")... " + Percent(got, total), got, total);
                    }, ct).ConfigureAwait(false);

                if (progress != null) progress("Unpacking Parakeet model...", ModelArchiveSize, ModelArchiveSize);
                await Task.Run(delegate
                {
                    ExtractTarBz2(archive, tmp, ct);
                    try { File.Delete(archive); } catch (Exception) { }

                    string modelPath = FindFile(tmp, "model.int8.onnx");
                    string tokensPath = FindFile(tmp, "tokens.txt");
                    if (modelPath == null || tokensPath == null)
                        throw new InvalidOperationException("The Parakeet archive was missing model files.");

                    string dstModel = Path.Combine(tmp, "model.int8.onnx");
                    string dstTokens = Path.Combine(tmp, "tokens.txt");
                    if (!string.Equals(Path.GetFullPath(modelPath), Path.GetFullPath(dstModel), StringComparison.OrdinalIgnoreCase))
                        File.Move(modelPath, dstModel);
                    if (!string.Equals(Path.GetFullPath(tokensPath), Path.GetFullPath(dstTokens), StringComparison.OrdinalIgnoreCase))
                        File.Move(tokensPath, dstTokens);

                    // Clean up extracted nested folder (and test_wavs) to save disk space.
                    foreach (string sub in Directory.GetDirectories(tmp))
                        DeleteDir(sub);

                    File.WriteAllText(Path.Combine(tmp, ".ready"), "1");
                    UnloadForce();
                    ReplaceDir(tmp, ModelDir);
                }, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                DeleteDir(tmp);
                throw;
            }
        }

        static void ExtractTarBz2(string archivePath, string destDir, CancellationToken ct)
        {
            string tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
            if (!File.Exists(tar)) tar = "tar.exe";
            var psi = new ProcessStartInfo(tar, "-xjf \"" + archivePath + "\" -C \"" + destDir + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            using (var p = Process.Start(psi))
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                while (!p.WaitForExit(150))
                {
                    if (ct.IsCancellationRequested)
                    {
                        try { p.Kill(); } catch (Exception) { }
                        ct.ThrowIfCancellationRequested();
                    }
                }
                string err = "";
                try
                {
                    if (errTask.Wait(3000)) err = errTask.Result;
                    outTask.Wait(1000);
                }
                catch (Exception) { }
                if (p.ExitCode != 0)
                    throw new InvalidOperationException("Could not unpack Parakeet archive: " + (err ?? "").Trim());
            }
        }

        static string FindFile(string root, string fileName)
        {
            foreach (string f in Directory.GetFiles(root, fileName, SearchOption.AllDirectories))
                return f;
            return null;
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
                using (ct.Register(delegate { try { res.Dispose(); } catch (Exception) { } }))
                using (var src = await res.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var dst = File.Create(destPath))
                using (var sha = SHA256.Create())
                {
                    try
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
                    }
                    catch (Exception)
                    {
                        if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                        throw;
                    }
                    ct.ThrowIfCancellationRequested();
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

        public static long DeleteModel()
        {
            if (!DownloadGate.Wait(0))
                throw new InvalidOperationException("Wait for Parakeet download to finish before removing it.");
            try
            {
                lock (Gate)
                {
                    if (activeOps > 0 || deleting)
                        throw new InvalidOperationException("Finish recording before removing Parakeet.");
                    deleting = true;
                    StopWorkerLocked();
                }
                NotifyBusyChanged();
                try
                {
                    long freed = DirBytes(ModelDir);
                    DeleteDir(ModelDir);
                    if (!StoreApp.IsPackaged && !HasRuntimeDlls(BundledRuntimeDir))
                    {
                        freed += DirBytes(RuntimeDir);
                        DeleteDir(RuntimeDir);
                    }
                    return freed;
                }
                finally
                {
                    lock (Gate) { deleting = false; }
                    NotifyBusyChanged();
                }
            }
            finally { DownloadGate.Release(); }
        }

        static void CleanupStaleTempDirs()
        {
            try
            {
                if (!Directory.Exists(Store.ModelsDir)) return;
                foreach (string d in Directory.GetDirectories(Store.ModelsDir))
                {
                    string name = Path.GetFileName(d);
                    if ((name.StartsWith("parakeet-", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("sherpa-runtime", StringComparison.OrdinalIgnoreCase)) &&
                        (name.Contains(".tmp.") || name.Contains(".bak.")))
                        DeleteDir(d);
                }
            }
            catch (Exception) { }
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

        // ---- Parent-side transcription via persistent child worker ----

        public static string TranscribeWav(byte[] wav)
        {
            if (wav == null || wav.Length <= 44) return "";
            if (!IsDownloaded())
                throw new InvalidOperationException("Parakeet isn't downloaded yet.");

            Interlocked.Increment(ref activeOps);
            NotifyBusyChanged();
            string tempWav = Path.Combine(Path.GetTempPath(), "yappity-pk-" + Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                File.WriteAllBytes(tempWav, wav);
                lock (Gate)
                {
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        bool wasWarm = workerProc != null && !workerProc.HasExited;
                        EnsureWorkerLocked();
                        string line;
                        bool timedOut;
                        try
                        {
                            workerIn.WriteLine(tempWav);
                            workerIn.Flush();
                            line = ReadLineWithTimeout(workerOut, 60000, out timedOut);
                        }
                        catch (IOException)
                        {
                            StopWorkerLocked();
                            if (wasWarm && attempt == 0) continue;
                            throw new InvalidOperationException("Parakeet worker pipe broke.");
                        }
                        if (timedOut)
                        {
                            StopWorkerLocked();
                            throw new InvalidOperationException("Parakeet worker timed out.");
                        }
                        if (line == null)
                        {
                            StopWorkerLocked();
                            if (wasWarm && attempt == 0) continue;
                            throw new InvalidOperationException("Parakeet worker stopped unexpectedly.");
                        }
                        if (line.StartsWith("OK:", StringComparison.Ordinal))
                        {
                            string b64 = line.Substring(3);
                            LastError = null;
                            return b64.Length == 0 ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                        }
                        string err = line.StartsWith("ERR:", StringComparison.Ordinal) ? line.Substring(4) : line;
                        LastError = err;
                        throw new InvalidOperationException(err);
                    }
                    throw new InvalidOperationException("Parakeet worker stopped unexpectedly.");
                }
            }
            catch (Exception e)
            {
                LastError = e.Message;
                throw;
            }
            finally
            {
                try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch (Exception) { }
                Interlocked.Decrement(ref activeOps);
                NotifyBusyChanged();
            }
        }

        public static void Unload()
        {
            lock (Gate)
            {
                if (activeOps > 0) return;
                StopWorkerLocked();
            }
        }

        public static void UnloadForce()
        {
            lock (Gate) { StopWorkerLocked(); }
        }

        static void EnsureWorkerLocked()
        {
            if (workerProc != null && !workerProc.HasExited) return;
            StopWorkerLocked();

            string exe = System.Windows.Forms.Application.ExecutablePath;
            var psi = new ProcessStartInfo(exe, "--parakeet-worker")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            var p = Process.Start(psi);
            var stderrBuf = new StringBuilder();
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                lock (stderrBuf)
                {
                    if (stderrBuf.Length < 4096)
                    {
                        if (stderrBuf.Length > 0) stderrBuf.AppendLine();
                        stderrBuf.Append(e.Data);
                    }
                }
            };
            p.BeginErrorReadLine();
            var wIn = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            var wOut = p.StandardOutput;

            bool timedOut;
            string ready = ReadLineWithTimeout(wOut, 30000, out timedOut);
            if (ready != "READY")
            {
                string errDetail = ready;
                try { wIn.Dispose(); } catch (Exception) { }
                try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
                try { p.WaitForExit(1000); } catch (Exception) { }
                try { p.Dispose(); } catch (Exception) { }
                if (string.IsNullOrEmpty(errDetail))
                {
                    lock (stderrBuf) { errDetail = stderrBuf.ToString(); }
                }
                if (!string.IsNullOrEmpty(errDetail) && errDetail.StartsWith("ERR:", StringComparison.Ordinal))
                    errDetail = errDetail.Substring(4);
                string fallback = timedOut ? "Parakeet worker timed out while starting." : "Could not start Parakeet worker.";
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(errDetail)
                    ? fallback
                    : errDetail.Trim());
            }

            workerProc = p;
            workerIn = wIn;
            workerOut = wOut;
        }

        static void StopWorkerLocked()
        {
            if (workerIn != null)
            {
                try { workerIn.WriteLine("QUIT"); workerIn.Flush(); } catch (Exception) { }
                try { workerIn.Dispose(); } catch (Exception) { }
                workerIn = null;
            }
            if (workerOut != null)
            {
                try { workerOut.Dispose(); } catch (Exception) { }
                workerOut = null;
            }
            if (workerProc != null)
            {
                try
                {
                    if (!workerProc.HasExited && !workerProc.WaitForExit(1500))
                        workerProc.Kill();
                }
                catch (Exception) { }
                try { workerProc.Dispose(); } catch (Exception) { }
                workerProc = null;
            }
        }

        static string ReadLineWithTimeout(StreamReader reader, int timeoutMs, out bool timedOut)
        {
            timedOut = false;
            var task = reader.ReadLineAsync();
            try
            {
                if (!task.Wait(timeoutMs))
                {
                    timedOut = true;
                    task.ContinueWith(delegate(Task<string> t) { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    return null;
                }
                return task.GetAwaiter().GetResult();
            }
            catch (AggregateException ae)
            {
                if (ae.InnerException != null) throw ae.InnerException;
                throw;
            }
        }

        // ---- Child-process worker entry point (`Yappity.exe --parakeet-worker`) ----

        public static int RunWorker()
        {
            var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            IntPtr recognizer = IntPtr.Zero;
            var allocs = new List<IntPtr>();
            try
            {
                string rtDir = ActiveRuntimeDir();
                if (rtDir == null)
                {
                    writer.WriteLine("ERR:Parakeet runtime DLLs are not ready.");
                    return 1;
                }
                string modelPath = Path.Combine(ModelDir, "model.int8.onnx");
                string tokensPath = Path.Combine(ModelDir, "tokens.txt");
                if (!File.Exists(modelPath) || !File.Exists(tokensPath))
                {
                    writer.WriteLine("ERR:Parakeet model files are missing.");
                    return 1;
                }

                Native.SetDllDirectory(rtDir);
                IntPtr ort = Native.LoadLibrary(Path.Combine(rtDir, "onnxruntime.dll"));
                if (ort == IntPtr.Zero)
                {
                    writer.WriteLine("ERR:Could not load sherpa onnxruntime.dll (error " + Marshal.GetLastWin32Error() + ").");
                    return 1;
                }
                IntPtr capi = Native.LoadLibrary(Path.Combine(rtDir, "sherpa-onnx-c-api.dll"));
                if (capi == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    Native.FreeLibrary(ort);
                    writer.WriteLine("ERR:Could not load sherpa-onnx-c-api.dll (error " + err + ").");
                    return 1;
                }

                var cfg = new SherpaOnnxOfflineRecognizerConfig();
                cfg.feat_config.sample_rate = Recorder.SampleRate;
                cfg.feat_config.feature_dim = 80;
                cfg.model_config.nemo_ctc.model = AllocUtf8(modelPath, allocs);
                cfg.model_config.tokens = AllocUtf8(tokensPath, allocs);
                cfg.model_config.num_threads = Math.Min(4, Math.Max(1, Environment.ProcessorCount / 2));
                cfg.model_config.debug = 0;
                cfg.model_config.provider = AllocUtf8("cpu", allocs);
                cfg.decoding_method = AllocUtf8("greedy_search", allocs);

                recognizer = SherpaOnnxCreateOfflineRecognizer(ref cfg);
                FreeAll(allocs);

                if (recognizer == IntPtr.Zero)
                {
                    writer.WriteLine("ERR:Failed to initialize Parakeet recognizer.");
                    return 1;
                }

                writer.WriteLine("READY");

                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0) continue;
                    if (line == "QUIT") break;
                    try
                    {
                        string text = TranscribeWavInWorker(recognizer, line);
                        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));
                        writer.WriteLine("OK:" + b64);
                    }
                    catch (Exception e)
                    {
                        writer.WriteLine("ERR:" + e.Message.Replace('\r', ' ').Replace('\n', ' '));
                    }
                }
                return 0;
            }
            catch (Exception e)
            {
                try { writer.WriteLine("ERR:" + e.Message.Replace('\r', ' ').Replace('\n', ' ')); } catch (Exception) { }
                return 1;
            }
            finally
            {
                FreeAll(allocs);
                if (recognizer != IntPtr.Zero)
                {
                    try { SherpaOnnxDestroyOfflineRecognizer(recognizer); } catch (Exception) { }
                }
            }
        }

        static string TranscribeWavInWorker(IntPtr recognizer, string wavPath)
        {
            byte[] wav = File.ReadAllBytes(wavPath);
            int sampleRate;
            float[] samples = DecodeWavToFloat(wav, out sampleRate);
            if (samples.Length == 0) return "";

            IntPtr stream = SherpaOnnxCreateOfflineStream(recognizer);
            if (stream == IntPtr.Zero)
                throw new InvalidOperationException("Could not create sherpa-onnx stream.");
            try
            {
                SherpaOnnxAcceptWaveformOffline(stream, sampleRate, samples, samples.Length);
                SherpaOnnxDecodeOfflineStream(recognizer, stream);
                IntPtr resPtr = SherpaOnnxGetOfflineStreamResult(stream);
                if (resPtr == IntPtr.Zero) return "";
                try
                {
                    IntPtr textPtr = Marshal.ReadIntPtr(resPtr);
                    return ReadUtf8(textPtr).Trim();
                }
                finally
                {
                    SherpaOnnxDestroyOfflineRecognizerResult(resPtr);
                }
            }
            finally
            {
                SherpaOnnxDestroyOfflineStream(stream);
            }
        }

        static float[] DecodeWavToFloat(byte[] wav, out int sampleRate)
        {
            sampleRate = Recorder.SampleRate;
            if (wav == null || wav.Length <= 44) return new float[0];
            int dataOffset = 44;
            int dataLength = wav.Length - 44;
            int audioFormat = 1;
            int channels = 1;
            int bitsPerSample = 16;

            // Parse RIFF/WAVE chunks cleanly so arbitrary test WAVs (with LIST/JUNK chunks) work too.
            if (wav.Length >= 12 && wav[0] == 'R' && wav[1] == 'I' && wav[2] == 'F' && wav[3] == 'F')
            {
                int pos = 12;
                while (pos + 8 <= wav.Length)
                {
                    string chunkId = Encoding.ASCII.GetString(wav, pos, 4);
                    int chunkSize = BitConverter.ToInt32(wav, pos + 4);
                    if (chunkSize < 0) break;
                    long next = (long)pos + 8 + chunkSize + (chunkSize & 1);
                    if (chunkId == "fmt " && pos + 24 <= wav.Length)
                    {
                        audioFormat = BitConverter.ToInt16(wav, pos + 8);
                        channels = Math.Max(1, (int)BitConverter.ToInt16(wav, pos + 10));
                        sampleRate = BitConverter.ToInt32(wav, pos + 12);
                        bitsPerSample = BitConverter.ToInt16(wav, pos + 22);
                    }
                    else if (chunkId == "data")
                    {
                        dataOffset = pos + 8;
                        dataLength = Math.Min(chunkSize, wav.Length - dataOffset);
                        break;
                    }
                    if (next <= pos || next > wav.Length) break;
                    pos = (int)next;
                }
            }

            if (audioFormat != 1 || bitsPerSample != 16 || dataLength < 2)
                throw new InvalidOperationException("Unsupported WAV format (expected 16-bit PCM).");
            if (sampleRate <= 0) sampleRate = Recorder.SampleRate;

            int frameBytes = 2 * channels;
            int frames = dataLength / frameBytes;
            float[] f = new float[frames];
            float peak = 0;
            for (int i = 0; i < frames; i++)
            {
                float sum = 0;
                int off = dataOffset + i * frameBytes;
                for (int c = 0; c < channels; c++)
                    sum += BitConverter.ToInt16(wav, off + c * 2) / 32768f;
                float v = sum / channels;
                float a = v < 0 ? -v : v;
                if (a > peak) peak = a;
                f[i] = v;
            }
            if (peak > 0.002f && peak < 0.25f)
            {
                float gain = Math.Min(10f, 0.35f / peak);
                for (int i = 0; i < frames; i++)
                {
                    float v = f[i] * gain;
                    f[i] = v > 0.98f ? 0.98f : (v < -0.98f ? -0.98f : v);
                }
            }
            return f;
        }

        static IntPtr AllocUtf8(string s, List<IntPtr> list)
        {
            if (string.IsNullOrEmpty(s)) return IntPtr.Zero;
            byte[] b = Encoding.UTF8.GetBytes(s);
            IntPtr p = Marshal.AllocHGlobal(b.Length + 1);
            Marshal.Copy(b, 0, p, b.Length);
            Marshal.WriteByte(p, b.Length, 0);
            list.Add(p);
            return p;
        }

        static void FreeAll(List<IntPtr> list)
        {
            foreach (IntPtr p in list)
                if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
            list.Clear();
        }

        static string ReadUtf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int len = 0;
            while (Marshal.ReadByte(p, len) != 0) len++;
            if (len == 0) return "";
            byte[] b = new byte[len];
            Marshal.Copy(p, b, 0, len);
            return Encoding.UTF8.GetString(b);
        }

        // ---- sherpa-onnx v2.0.3 C API P/Invoke definitions ----

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxFeatureConfig
        {
            public int sample_rate;
            public int feature_dim;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineTransducerModelConfig
        {
            public IntPtr encoder;
            public IntPtr decoder;
            public IntPtr joiner;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineParaformerModelConfig
        {
            public IntPtr model;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineNemoEncDecCtcModelConfig
        {
            public IntPtr model;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineWhisperModelConfig
        {
            public IntPtr encoder;
            public IntPtr decoder;
            public IntPtr language;
            public IntPtr task;
            public int tail_paddings;
            public int enable_token_timestamps;
            public int enable_segment_timestamps;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineTdnnModelConfig
        {
            public IntPtr model;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineSenseVoiceModelConfig
        {
            public IntPtr model;
            public IntPtr language;
            public int use_itn;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineMoonshineModelConfig
        {
            public IntPtr preprocessor;
            public IntPtr encoder;
            public IntPtr uncached_decoder;
            public IntPtr cached_decoder;
            public IntPtr merged_decoder;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineFireRedAsrModelConfig
        {
            public IntPtr encoder;
            public IntPtr decoder;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineDolphinModelConfig
        {
            public IntPtr model;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineZipformerCtcModelConfig
        {
            public IntPtr model;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineCanaryModelConfig
        {
            public IntPtr encoder;
            public IntPtr decoder;
            public IntPtr src_lang;
            public IntPtr tgt_lang;
            public int use_pnc;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineWenetCtcModelConfig
        {
            public IntPtr model;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineOmnilingualAsrCtcModelConfig
        {
            public IntPtr model;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineMedAsrCtcModelConfig
        {
            public IntPtr model;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineFunASRNanoModelConfig
        {
            public IntPtr encoder_adaptor;
            public IntPtr llm;
            public IntPtr embedding;
            public IntPtr tokenizer;
            public IntPtr system_prompt;
            public IntPtr user_prompt;
            public int max_new_tokens;
            public float temperature;
            public float top_p;
            public int seed;
            public IntPtr language;
            public int itn;
            public IntPtr hotwords;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineFireRedAsrCtcModelConfig
        {
            public IntPtr model;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineQwen3ASRModelConfig
        {
            public IntPtr conv_frontend;
            public IntPtr encoder;
            public IntPtr decoder;
            public IntPtr tokenizer;
            public int max_total_len;
            public int max_new_tokens;
            public float temperature;
            public float top_p;
            public int seed;
            public IntPtr hotwords;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineCohereTranscribeModelConfig
        {
            public IntPtr encoder;
            public IntPtr decoder;
            public IntPtr language;
            public int use_punct;
            public int use_itn;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineModelConfig
        {
            public SherpaOnnxOfflineTransducerModelConfig transducer;
            public SherpaOnnxOfflineParaformerModelConfig paraformer;
            public SherpaOnnxOfflineNemoEncDecCtcModelConfig nemo_ctc;
            public SherpaOnnxOfflineWhisperModelConfig whisper;
            public SherpaOnnxOfflineTdnnModelConfig tdnn;
            public IntPtr tokens;
            public int num_threads;
            public int debug;
            public IntPtr provider;
            public IntPtr model_type;
            public IntPtr modeling_unit;
            public IntPtr bpe_vocab;
            public IntPtr telespeech_ctc;
            public SherpaOnnxOfflineSenseVoiceModelConfig sense_voice;
            public SherpaOnnxOfflineMoonshineModelConfig moonshine;
            public SherpaOnnxOfflineFireRedAsrModelConfig fire_red_asr;
            public SherpaOnnxOfflineDolphinModelConfig dolphin;
            public SherpaOnnxOfflineZipformerCtcModelConfig zipformer_ctc;
            public SherpaOnnxOfflineCanaryModelConfig canary;
            public SherpaOnnxOfflineWenetCtcModelConfig wenet_ctc;
            public SherpaOnnxOfflineOmnilingualAsrCtcModelConfig omnilingual;
            public SherpaOnnxOfflineMedAsrCtcModelConfig medasr;
            public SherpaOnnxOfflineFunASRNanoModelConfig funasr_nano;
            public SherpaOnnxOfflineFireRedAsrCtcModelConfig fire_red_asr_ctc;
            public SherpaOnnxOfflineQwen3ASRModelConfig qwen3_asr;
            public SherpaOnnxOfflineCohereTranscribeModelConfig cohere_transcribe;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineLMConfig
        {
            public IntPtr model;
            public float scale;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxHomophoneReplacerConfig
        {
            public IntPtr dict_dir;
            public IntPtr lexicon;
            public IntPtr rule_fsts;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineCtcFstDecoderConfig
        {
            public IntPtr graph;
            public int max_active;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SherpaOnnxOfflineRecognizerConfig
        {
            public SherpaOnnxFeatureConfig feat_config;
            public SherpaOnnxOfflineModelConfig model_config;
            public SherpaOnnxOfflineLMConfig lm_config;
            public IntPtr decoding_method;
            public int max_active_paths;
            public IntPtr hotwords_file;
            public float hotwords_score;
            public IntPtr rule_fsts;
            public IntPtr rule_fars;
            public float blank_penalty;
            public SherpaOnnxHomophoneReplacerConfig hr;
            public SherpaOnnxOfflineCtcFstDecoderConfig ctc_fst_decoder_config;
        }

        [DllImport("sherpa-onnx-c-api.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr SherpaOnnxCreateOfflineRecognizer(ref SherpaOnnxOfflineRecognizerConfig config);

        [DllImport("sherpa-onnx-c-api.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void SherpaOnnxDestroyOfflineRecognizer(IntPtr recognizer);

        [DllImport("sherpa-onnx-c-api.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr SherpaOnnxCreateOfflineStream(IntPtr recognizer);

        [DllImport("sherpa-onnx-c-api.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void SherpaOnnxDestroyOfflineStream(IntPtr stream);

        [DllImport("sherpa-onnx-c-api.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void SherpaOnnxAcceptWaveformOffline(IntPtr stream, int sample_rate, float[] samples, int n);

        [DllImport("sherpa-onnx-c-api.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void SherpaOnnxDecodeOfflineStream(IntPtr recognizer, IntPtr stream);

        [DllImport("sherpa-onnx-c-api.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr SherpaOnnxGetOfflineStreamResult(IntPtr stream);

        [DllImport("sherpa-onnx-c-api.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern void SherpaOnnxDestroyOfflineRecognizerResult(IntPtr result);
    }
}
