using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

// Shared by both desktop launchers. All writes are relative to the extracted app.
internal static class PortableSetup
{
    private static readonly string Root = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
    private static readonly string Runtime = Path.Combine(Root, ".runtime", "v1");
    private static readonly string Python = Path.Combine(Runtime, "python", "python.exe");
    public static string WorkingDirectory { get; private set; }
    private static readonly string Cache = Path.Combine(Root, "downloads", "setup");
    private const string ArgosRevision = "5d65831325b9a7971431e532d2e8c98e0c577090";

    private static bool Complete(string folder)
    {
        string[] required = {
            "models/ggml-base.en-q5_1.bin", "models/ggml-silero-v5.1.2.bin",
            "models/argos/en_ar/model/model.bin", "models/argos/en_ar/sentencepiece.model",
            "whisper-nightly/Release/whisper.dll", "whisper-nightly/Release/ggml.dll",
            "dependencies/argostranslate/translate.py", "dependencies/numpy/__init__.py",
            "dependencies/sounddevice.py", "dependencies/ctranslate2/ctranslate2.dll"
        };
        return required.All(file => File.Exists(Path.Combine(folder, file)));
    }

    private static string Hash(string path)
    {
        using (var input = File.OpenRead(path))
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
    }

    private static string Download(string url, string digest)
    {
        var path = Path.Combine(Cache, digest);
        if (File.Exists(path) && Hash(path) == digest) return path;
        string partial = path + ".part";
        for (int attempt = 1; ; attempt++) {
            try {
                using (var client = new WebClient()) {
                    client.Headers[HttpRequestHeader.UserAgent] = "LiveArabicCaptions-Setup/1";
                    client.DownloadFile(url, partial);
                }
                if (Hash(partial) != digest) throw new InvalidDataException("Checksum mismatch.");
                if (File.Exists(path)) File.Replace(partial, path, null);
                else File.Move(partial, path);
                return path;
            } catch (Exception error) {
                if (attempt >= 3)
                    throw new IOException("Could not download " + new Uri(url).Segments.Last() +
                                          " from " + new Uri(url).Host + ". " + error.Message, error);
                Thread.Sleep(attempt * 1000);
            }
        }
    }

    private static void Extract(string archive, string folder, string prefix = "")
    {
        string root = Path.GetFullPath(Path.Combine(Runtime, folder)) + Path.DirectorySeparatorChar;
        using (var zip = ZipFile.OpenRead(archive)) {
            foreach (var entry in zip.Entries) {
                if (entry.Name.Length == 0 || !entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var relative = entry.FullName.Substring(prefix.Length);
                if (folder == "dependencies" && relative.StartsWith("msvc_runtime-") &&
                    relative.Contains(".data/data/")) {
                    if (relative.Contains("/Scripts/")) continue;
                    entry.ExtractToFile(Path.Combine(Runtime, "python", entry.Name), true);
                    continue;
                }
                var file = Path.GetFullPath(Path.Combine(root, relative));
                if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Invalid archive path.");
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                entry.ExtractToFile(file, true);
            }
        }
    }

    private static void Install(Action<string> progress)
    {
        if (new DriveInfo(Path.GetPathRoot(Root)).AvailableFreeSpace < 1024L * 1024 * 1024)
            throw new IOException("Free at least 1 GB on the app drive and reopen the app.");
        Directory.CreateDirectory(Cache);
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        ServicePointManager.DefaultConnectionLimit = 5;
        progress("Downloading portable Python…");
        Extract(Download("https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip",
                         "4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3"), "python");
        progress("Downloading whisper.cpp for Windows…");
        Extract(Download("https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip",
                         "ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b"), "whisper-nightly");
        progress("Downloading the English speech model (60 MB)…");
        var models = Directory.CreateDirectory(Path.Combine(Runtime, "models")).FullName;
        File.Copy(Download("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en-q5_1.bin",
                           "4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f"),
                  Path.Combine(models, "ggml-base.en-q5_1.bin"), true);
        progress("Downloading the speech detector…");
        File.Copy(Download("https://huggingface.co/ggml-org/whisper-vad/resolve/e5614ed76a5dd4b03fad5068c89efcd2617a9d1e/ggml-silero-v5.1.2.bin",
                           "29940d98d42b91fbd05ce489f3ecf7c72f0a42f027e4875919a28fb4c04ea2cf"),
                  Path.Combine(models, "ggml-silero-v5.1.2.bin"), true);
        progress("Downloading the English-to-Arabic model (89 MB)…");
        Extract(Download("https://huggingface.co/TiberiuCristianLeon/Argostranslate/resolve/da0645fca7c79794f632f394627a6784528006c9/translate-en_ar-1_0.argosmodel",
                         "e2a6e84337f7ebbb55f9dc61dcba3a861c0d786ae5a46fa198fd8d6473f5c775"), "models/argos");
        progress("Downloading Argos Translate…");
        Extract(Download("https://codeload.github.com/argosopentech/argos-translate/zip/" + ArgosRevision,
                         "9c22ac188a3c910340577646901e41f67b16f1c94490321328995203b64d0c51"),
                "dependencies/argostranslate", "argos-translate-" + ArgosRevision + "/argostranslate/");
        string[] wheels;
        using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("wheels.lock")))
            wheels = reader.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        int completed = 0;
        Parallel.ForEach(wheels, new ParallelOptions { MaxDegreeOfParallelism = 4 }, line => {
            var fields = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            Extract(Download(fields[1], fields[0]), "dependencies");
            progress("Installing local packages " + Interlocked.Increment(ref completed) + " / " + wheels.Length);
        });
        if (!Complete(Runtime) || !File.Exists(Python)) throw new IOException("Setup files are incomplete.");
    }

    private static void UnpackResource(string name, string destination)
    {
        using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) {
            var path = Path.Combine(Runtime, destination);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var sha = SHA256.Create()) {
                var expected = BitConverter.ToString(sha.ComputeHash(source)).Replace("-", "").ToLowerInvariant();
                if (File.Exists(path) && Hash(path) == expected) return;
            }
            source.Position = 0;
            using (var output = File.Create(path)) source.CopyTo(output);
        }
    }

    public static string Prepare(Action<string> progress)
    {
        Directory.CreateDirectory(Path.Combine(Root, "temp"));
        var existing = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            @".cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe");
        if (Complete(Root) && File.Exists(existing) && File.Exists(Path.Combine(Root, "captions.py"))) {
            WorkingDirectory = Root;
            return existing;
        }
        WorkingDirectory = Runtime;
        Directory.CreateDirectory(Runtime);
        using (var setupLock = new FileStream(Path.Combine(Runtime, "setup.lock"),
                                              FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
            var marker = Path.Combine(Runtime, "ready");
            if (!File.Exists(marker) || !File.Exists(Python) || !Complete(Runtime)) {
                if (File.Exists(marker)) File.Delete(marker);
                Install(progress);
                File.WriteAllText(marker, "1");
            }
            UnpackResource("captions.py", "captions.py");
            UnpackResource("whisper_cpu.py", "whisper_cpu.py");
            UnpackResource("continuous-test.wav", "downloads/continuous-test.wav");
            return Python;
        }
    }
}
