using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Yappity
{
    // One fix: when Whisper writes `Heard`, Yappity types `Write` instead.
    public sealed class WordFix
    {
        public string Heard;
        public string Write;
        public WordFix(string heard, string write) { Heard = heard; Write = write; }
    }

    // The user's dictionary, kept in dictionary.json next to the settings.
    // It's its own file (not part of settings.json) so it can be exported, imported and later
    // synced without carrying the API key or shortcuts along. The same file format is meant for
    // Yappity on Android too:
    //   { "format": "yappity-dictionary", "version": 1,
    //     "words": ["Yappity", "Groq"],
    //     "fixes": [ { "heard": "yapity", "write": "Yappity" } ] }
    public sealed class WordBook
    {
        public const string Format = "yappity-dictionary";
        public const int MaxPromptChars = 500; // Whisper only reads about 224 tokens of prompt
        const long MaxImportBytes = 1024 * 1024;

        public readonly List<string> Words = new List<string>();
        public readonly List<WordFix> Fixes = new List<WordFix>();
        readonly HashSet<string> wordSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, WordFix> fixByHeard = new Dictionary<string, WordFix>(StringComparer.OrdinalIgnoreCase);
        Regex fixer;
        Dictionary<string, string> fixMap;

        public static readonly string FilePath = Path.Combine(Store.Dir, "dictionary.json");

        // Loads dictionary.json. The first time, it moves over the old comma list from Settings.
        public static WordBook Load(Settings oldSettings)
        {
            var book = new WordBook();
            try
            {
                if (File.Exists(FilePath))
                {
                    book.Read(File.ReadAllText(FilePath));
                    return book;
                }
            }
            catch (Exception e) { Store.Log("Dictionary unreadable, starting empty: " + e.Message); return book; }

            if (oldSettings != null && !string.IsNullOrWhiteSpace(oldSettings.Vocabulary))
                book.SetWords(oldSettings.Vocabulary);
            else
            {
                // A brand new dictionary starts with one example of each, so people see how it works.
                book.AddWord("Yappity");
                book.AddFix("yapity", "Yappity", true);
            }
            try { book.Save(); } catch (Exception e) { Store.Log("Couldn't save the dictionary: " + e.Message); }
            return book;
        }

        public void Save() { Store.WriteAtomic(FilePath, ToJson()); }

        // ---- Text the Settings page shows and edits ----

        public string WordsText { get { return string.Join(", ", Words); } }

        public string FixesText
        {
            get
            {
                var sb = new StringBuilder();
                foreach (var f in Fixes)
                {
                    if (sb.Length > 0) sb.Append("\r\n");
                    sb.Append(f.Heard).Append(" -> ").Append(f.Write);
                }
                return sb.ToString();
            }
        }

        // Commas or new lines separate words. Duplicates are dropped, first spelling wins.
        public void SetWords(string text)
        {
            Words.Clear();
            wordSet.Clear();
            foreach (string part in (text ?? "").Split(new[] { ',', '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
                AddWord(part);
        }

        // One fix per line: "heard -> write". "=>", "→" and "=" work too.
        public void SetFixes(string text)
        {
            Fixes.Clear();
            fixByHeard.Clear();
            foreach (string line in (text ?? "").Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string heard, write;
                if (SplitFix(line, out heard, out write)) AddFix(heard, write, true);
            }
            fixer = null;
        }

        static bool SplitFix(string line, out string heard, out string write)
        {
            heard = write = null;
            foreach (string sep in new[] { "->", "=>", "→", "=" })
            {
                int i = line.IndexOf(sep, StringComparison.Ordinal);
                if (i < 0) continue;
                heard = line.Substring(0, i).Trim();
                write = line.Substring(i + sep.Length).Trim();
                return heard.Length > 0 && write.Length > 0;
            }
            return false;
        }

        bool AddWord(string word)
        {
            string w = Clean(word);
            if (w.Length == 0 || !wordSet.Add(w)) return false;
            Words.Add(w);
            return true;
        }

        // Returns true when this was a new fix or changed an existing one.
        bool AddFix(string heard, string write, bool replace)
        {
            string h = Clean(heard), w = Clean(write);
            if (h.Length == 0 || w.Length == 0) return false;
            WordFix existing;
            if (fixByHeard.TryGetValue(h, out existing))
            {
                if (!replace || existing.Write == w) return false;
                existing.Write = w;
                return true;
            }
            var added = new WordFix(h, w);
            Fixes.Add(added);
            fixByHeard[h] = added;
            return true;
        }

        static string Clean(string s) { return Regex.Replace((s ?? "").Trim(), @"\s+", " "); }

        // ---- Using it ----

        // Spelling hints for Whisper, most important (first) words first, cut to fit the prompt.
        public string ToPrompt()
        {
            var sb = new StringBuilder();
            foreach (string w in Words)
            {
                if (sb.Length + w.Length + 2 > MaxPromptChars) break;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(w);
            }
            return sb.ToString();
        }

        // Swaps whole words or phrases, ignoring case. Longer phrases win over shorter ones.
        public string Apply(string text)
        {
            if (string.IsNullOrEmpty(text) || Fixes.Count == 0) return text;
            if (fixer == null)
            {
                var sorted = new List<WordFix>(Fixes);
                sorted.Sort(delegate(WordFix a, WordFix b) { return b.Heard.Length.CompareTo(a.Heard.Length); });
                fixMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var parts = new List<string>();
                foreach (var f in sorted)
                {
                    string key = Clean(f.Heard);
                    if (fixMap.ContainsKey(key)) continue;
                    fixMap[key] = f.Write;
                    parts.Add(Regex.Escape(key).Replace(@"\ ", @"\s+"));
                }
                fixer = new Regex(@"(?<!\w)(?:" + string.Join("|", parts) + @")(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            return fixer.Replace(text, delegate(Match m)
            {
                string w;
                return fixMap.TryGetValue(Clean(m.Value), out w) ? w : m.Value;
            });
        }

        // ---- The file ----

        public string ToJson()
        {
            var fixes = new List<object>();
            foreach (var f in Fixes)
            {
                var o = new Dictionary<string, object>();
                o["heard"] = f.Heard;
                o["write"] = f.Write;
                fixes.Add(o);
            }
            var root = new Dictionary<string, object>();
            root["format"] = Format;
            root["version"] = 1;
            root["words"] = Words;
            root["fixes"] = fixes;
            return Json.Serialize(root);
        }

        public string ToText()
        {
            var sb = new StringBuilder();
            foreach (string w in Words) sb.AppendLine(w);
            if (Words.Count > 0 && Fixes.Count > 0) sb.AppendLine();
            foreach (var f in Fixes) sb.Append(f.Heard).Append(" -> ").AppendLine(f.Write);
            return sb.ToString();
        }

        void Read(string json)
        {
            var root = Json.Parse(json) as Dictionary<string, object>;
            if (root == null) throw new FormatException("That isn't a Yappity dictionary file.");
            object format;
            if (!root.TryGetValue("format", out format) || format == null || format.ToString() != Format)
                throw new FormatException("That isn't a Yappity dictionary file.");
            if (!root.ContainsKey("words") && !root.ContainsKey("fixes"))
                throw new FormatException("That file has no words or fixes in it.");

            object words;
            if (root.TryGetValue("words", out words) && words is IEnumerable && !(words is string))
                foreach (object w in (IEnumerable)words)
                    if (w != null) AddWord(w.ToString());

            object fixes;
            if (root.TryGetValue("fixes", out fixes) && fixes is IEnumerable && !(fixes is string))
                foreach (object item in (IEnumerable)fixes)
                {
                    var f = item as Dictionary<string, object>;
                    if (f == null) continue;
                    object h, w;
                    if (f.TryGetValue("heard", out h) && f.TryGetValue("write", out w) && h != null && w != null)
                        AddFix(h.ToString(), w.ToString(), true);
                }
            fixer = null;
        }

        void ReadText(string text)
        {
            foreach (char c in text)
                if (c < ' ' && c != '\r' && c != '\n' && c != '\t')
                    throw new FormatException("That doesn't look like a text dictionary file.");

            string trimmed = text.TrimStart();
            if (trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                Read(text);
                return;
            }

            foreach (string rawLine in text.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                string heard, write;
                if (SplitFix(line, out heard, out write))
                {
                    AddFix(heard, write, true);
                    continue;
                }
                foreach (string part in line.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                    AddWord(part);
            }

            if (Words.Count == 0 && Fixes.Count == 0)
                throw new FormatException("That file has no words or fixes in it.");
            fixer = null;
        }

        public void Export(string path)
        {
            string content = string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase) ? ToJson() : ToText();
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        // Merges a file into this dictionary. Nothing already here is removed.
        // For a fix you already have, the imported spelling wins.
        public string Import(string path)
        {
            if (new FileInfo(path).Length > MaxImportBytes) throw new FormatException("That file is too big to be a dictionary.");
            string raw = File.ReadAllText(path);
            var incoming = new WordBook();
            if (string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
                incoming.Read(raw);
            else
                incoming.ReadText(raw);
            int words = 0, fixes = 0;
            foreach (string w in incoming.Words) if (AddWord(w)) words++;
            foreach (var f in incoming.Fixes) if (AddFix(f.Heard, f.Write, true)) fixes++;
            fixer = null;
            if (words == 0 && fixes == 0) return "You already had everything in that file.";
            return "Added " + Count(words, "word") + (words > 0 && fixes > 0 ? " and " : "") + (fixes > 0 || words == 0 ? Count(fixes, "fix") : "") + ".";
        }

        static string Count(int n, string noun)
        {
            if (n == 0) return "";
            return n + " " + (n == 1 ? noun : noun == "fix" ? "fixes" : noun + "s");
        }
    }
}
