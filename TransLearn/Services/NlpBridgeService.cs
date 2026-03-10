// ============================================================
// NlpBridgeService.cs
// 역할 : Python NLP 스크립트(nlp_analyzer.py)를 서브프로세스로 호출하는 브릿지.
//
// 우선순위
//   1순위: Python/nlp_analyzer.exe  (PyInstaller 번들, 배포용)
//   2순위: python + nlp_analyzer.py (개발 환경)
//   3순위: C# 내장 폴백             (Python 미설치 시 기본 빈도 분석)
//
// 주요 메서드
//   AnalyzeSentencesAsync(sentences) — 영어 문장 → WordEntry 목록
//   GenerateQuizAsync(words, count)  — WordEntry → QuizItem 목록
// ============================================================
using System.Diagnostics;
using System.Text.Json;
using System.IO;
using TransLearn.Models;

namespace TransLearn.Services;

/// <summary>
/// Python NLP 스크립트를 서브프로세스로 호출.
/// 우선순위: 사용자 지정 경로 → PATH 자동 탐색(python/py/python3)
/// </summary>
public class NlpBridgeService
{
    private readonly string _scriptPath;
    private string? _pythonExe;

    // 앱 전역에서 사용자 지정 경로를 바꿀 수 있도록 static
    public static string? CustomPythonPath
    {
        get => SecureKeyStorage.Load("python_path");
        set
        {
            if (string.IsNullOrWhiteSpace(value))
                SecureKeyStorage.Delete("python_path");
            else
                SecureKeyStorage.Save("python_path", value);
        }
    }

    public NlpBridgeService()
    {
        _scriptPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "Python", "nlp_analyzer.py");
        _pythonExe = ResolvePython();
    }

    // ── Python 실행 파일 결정 ────────────────────────────────────────────
    private static string? ResolvePython()
    {
        // 1순위: 사용자가 설정에서 직접 지정한 경로
        var custom = CustomPythonPath;
        if (!string.IsNullOrWhiteSpace(custom))
        {
            if (TryPython(custom, out var ver))
            {
                Debug.WriteLine($"[NLP] Custom Python OK: {custom} ({ver})");
                return custom;
            }
            Debug.WriteLine($"[NLP] Custom path failed: {custom}");
        }

        // 2순위: PATH 자동 탐색 (python → py → python3)
        foreach (var exe in new[] { "python", "py", "python3" })
        {
            if (TryPython(exe, out var ver))
            {
                Debug.WriteLine($"[NLP] Found Python on PATH: {exe} ({ver})");
                return exe;
            }
        }
        Debug.WriteLine("[NLP] Python not found. Using C# fallback.");
        return null;
    }

    private static bool TryPython(string exe, out string version)
    {
        version = "";
        try
        {
            var psi = new ProcessStartInfo(exe, "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
            if (p?.ExitCode == 0)
            {
                version = (p.StandardOutput.ReadToEnd() +
                           p.StandardError.ReadToEnd()).Trim();
                return true;
            }
        }
        catch { /* ignore */ }
        return false;
    }

    /// <summary>현재 Python 실행 파일 경로 (null이면 미설치)</summary>
    public string? PythonExe => _pythonExe;

    public bool IsAvailable => _pythonExe != null && File.Exists(_scriptPath);

    /// <summary>설정 변경 후 경로를 다시 탐색</summary>
    public void Reload() => _pythonExe = ResolvePython();

    /// <summary>현재 상태 요약 문자열 (UI 표시용)</summary>
    public string StatusSummary()
    {
        if (_pythonExe == null)
            return "❌ Python 미감지 — C# 기본 분석 사용 중";
        if (!File.Exists(_scriptPath))
            return $"⚠️ Python 있음({_pythonExe}) 但 스크립트 없음: {_scriptPath}";

        TryPython(_pythonExe, out var ver);
        bool hasSpacy = CheckSpacy();
        return hasSpacy
            ? $"✅ Python {ver}  •  spaCy 감지됨 ({_pythonExe})"
            : $"⚠️ Python {ver}  •  spaCy 미설치 → pip install spacy && python -m spacy download en_core_web_sm";
    }

    private bool CheckSpacy()
    {
        if (_pythonExe == null) return false;
        try
        {
            var psi = new ProcessStartInfo(_pythonExe, "-c \"import spacy; spacy.load('en_core_web_sm')\"")
            {
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }

    // ── 문장 분석 ────────────────────────────────────────────────────────
    public async Task<List<WordEntry>> AnalyzeSentencesAsync(IEnumerable<string> sentences)
    {
        var sentList = sentences.ToList();
        if (sentList.Count == 0) return new();

        if (!IsAvailable)
            return CSharpFallbackAnalyze(sentList);

        var output = await RunScriptAsync("analyze", sentList.Count, sentList);
        if (string.IsNullOrWhiteSpace(output))
            return CSharpFallbackAnalyze(sentList);

        try
        {
            var raw = JsonSerializer.Deserialize<List<JsonElement>>(output.Trim());
            if (raw == null || raw.Count == 0)
                return CSharpFallbackAnalyze(sentList);

            return raw.Select(e => new WordEntry
            {
                Lemma = e.GetProperty("lemma").GetString() ?? "",
                Pos = e.GetProperty("pos").GetString() ?? "",
                Frequency = e.GetProperty("frequency").GetInt32(),
                GdexScore = e.GetProperty("gdex_score").GetDouble(),
                ExampleSentence = e.GetProperty("example_sentence").GetString() ?? "",
            }).ToList();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NLP] parse error: {ex.Message}");
            return CSharpFallbackAnalyze(sentList);
        }
    }

    // ── 퀴즈 생성 ────────────────────────────────────────────────────────
    public async Task<List<QuizItem>> GenerateQuizAsync(List<WordEntry> words, int count = 10)
    {
        if (words.Count < 4) return new();
        if (!IsAvailable) return CSharpFallbackQuiz(words, words, count);

        var payload = words.Select(w => new
        {
            word_id = w.Id,
            lemma = w.Lemma,
            pos = w.Pos,
            frequency = w.Frequency,
            gdex_score = w.GdexScore,
            example_sentence = w.ExampleSentence,
        });

        var output = await RunScriptAsync($"quiz {count}", words.Count, payload);
        if (string.IsNullOrWhiteSpace(output))
            return CSharpFallbackQuiz(words, words, count);

        try
        {
            var raw = JsonSerializer.Deserialize<List<JsonElement>>(output.Trim());
            if (raw == null || raw.Count == 0)
                return CSharpFallbackQuiz(words, words, count);

            return raw.Select(e =>
            {
                long wid = 0;
                if (e.TryGetProperty("word_id", out var wp) &&
                    wp.ValueKind == JsonValueKind.Number)
                    wid = wp.GetInt64();
                if (wid == 0)
                {
                    var lemma = e.GetProperty("correct").GetString() ?? "";
                    wid = words.FirstOrDefault(w => w.Lemma == lemma)?.Id ?? 0;
                }
                return new QuizItem
                {
                    WordId = wid,
                    Question = e.GetProperty("question").GetString() ?? "",
                    Sentence = e.GetProperty("sentence").GetString() ?? "",
                    Correct = e.GetProperty("correct").GetString() ?? "",
                    Choices = e.GetProperty("choices").EnumerateArray()
                                .Select(x => x.GetString() ?? "").ToList(),
                    Pos = e.GetProperty("pos").GetString() ?? "",
                };
            }).ToList();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NLP quiz] parse error: {ex.Message}");
            return CSharpFallbackQuiz(words, words, count);
        }
    }

    // ── 공통 스크립트 실행 ───────────────────────────────────────────────
    private async Task<string?> RunScriptAsync(string command, int itemCount, object input)
    {
        var inputJson = JsonSerializer.Serialize(input);
        var psi = new ProcessStartInfo(_pythonExe!, $"\"{_scriptPath}\" {command}")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = System.Text.Encoding.UTF8,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };

        using var proc = Process.Start(psi)!;
        await proc.StandardInput.WriteLineAsync(inputJson);
        proc.StandardInput.Close();

        var output = await proc.StandardOutput.ReadToEndAsync();
        var error = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (!string.IsNullOrWhiteSpace(error))
            Debug.WriteLine($"[NLP stderr/{command}] {error.Trim()}");

        return output;
    }

    // ── C# 폴백 ─────────────────────────────────────────────────────────
    public static List<WordEntry> CSharpFallbackAnalyze(List<string> sentences)
    {
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the","a","an","is","are","was","were","be","been","being","have","has",
            "had","do","does","did","will","would","could","should","may","might",
            "can","of","in","to","for","on","at","by","with","from","as","or","and",
            "but","not","this","that","it","i","you","he","she","we","they","what",
            "which","who","how","when","where","if","just","also","very","so","up",
            "its","my","your","get","got","all","one","two","more","than","then"
        };
        var freq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var example = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sent in sentences)
        {
            foreach (var raw in sent.Split(new[] { ' ', '\t', '\n', '\r' },
                                            StringSplitOptions.RemoveEmptyEntries))
            {
                var w = System.Text.RegularExpressions.Regex
                    .Replace(raw, @"[^a-zA-Z'-]", "")
                    .Trim('-', '\'').ToLowerInvariant();
                if (w.Length < 3 || stop.Contains(w)) continue;
                freq.TryGetValue(w, out var cur);
                freq[w] = cur + 1;
                if (!example.ContainsKey(w)) example[w] = sent;
            }
        }
        return freq.OrderByDescending(kv => kv.Value)
            .Select(kv => new WordEntry
            {
                Lemma = kv.Key,
                Pos = "WORD",
                Frequency = kv.Value,
                GdexScore = Math.Min(1.0, 0.3 + kv.Value * 0.05),
                ExampleSentence = example.GetValueOrDefault(kv.Key, ""),
            }).ToList();
    }

    public static List<QuizItem> CSharpFallbackQuiz(
        List<WordEntry> pool, List<WordEntry> all, int count)
    {
        if (pool.Count < 4) return new();
        var rng = new Random();
        var items = pool.OrderBy(_ => rng.Next()).Take(count).ToList();
        return items.Select(w =>
        {
            var wrong = all.Where(x => x.Lemma != w.Lemma)
                .OrderBy(x => Math.Abs(x.Frequency - w.Frequency))
                .Take(6).OrderBy(_ => rng.Next()).Take(3)
                .Select(x => x.Lemma).ToList();
            wrong.Add(w.Lemma);
            wrong = wrong.OrderBy(_ => rng.Next()).ToList();
            var blank = w.ExampleSentence.Length > 0
                ? System.Text.RegularExpressions.Regex.Replace(
                    w.ExampleSentence,
                    System.Text.RegularExpressions.Regex.Escape(w.Lemma),
                    "_____",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                : $"_____ ({w.Lemma})";
            return new QuizItem
            {
                WordId = w.Id,
                Question = "다음 문장에서 빈칸에 알맞은 단어는?",
                Sentence = blank,
                Correct = w.Lemma,
                Choices = wrong,
                Pos = w.Pos,
            };
        }).ToList();
    }
}
