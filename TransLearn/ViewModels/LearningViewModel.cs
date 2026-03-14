// ============================================================
// LearningViewModel.cs
// 역할 : LearningView의 MVVM ViewModel.
//        NLP 분석 → 단어장 구성 → 적응형 퀴즈 생성을 담당.
//
// 주요 기능
//   AnalyzeCommand     — 미분석 번역 기록 → NLP → DB 단어 저장
//   GenerateQuizCommand— LearnPriority 기반 퀴즈 생성 (어려운 단어 우선)
//   RateWordCommand    — 👍/👎 수동 평가 → DB 반영 → LearnPriority 재계산
//   AnswerQuizCommand  — 퀴즈 답변 → 자동 평가 반영
// ============================================================
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using TransLearn.Models;
using TransLearn.Services;

namespace TransLearn.ViewModels;

public partial class LearningViewModel : ObservableObject
{
    private readonly NlpBridgeService _nlp = new();

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _nlpAvailable;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private int _activeTab;    // 0=단어장, 1=퀴즈

    // ── 단어장 ──────────────────────────────────────────────────────────
    public ObservableCollection<WordEntry> Words { get; } = new();

    // ── 퀴즈 ────────────────────────────────────────────────────────────
    public ObservableCollection<QuizItem> Quiz { get; } = new();
    [ObservableProperty] private int _quizScore;
    [ObservableProperty] private int _quizTotal;
    [ObservableProperty] private bool _quizFinished;
    [ObservableProperty] private int _currentQuizIndex;
    [ObservableProperty] private QuizItem? _currentQuiz;

    public LearningViewModel()
    {
        NlpAvailable = _nlp.IsAvailable;
        StatusText = NlpAvailable
            ? "📊 학습 데이터 분석 준비 완료"
            : "⚠️ Python/spaCy 미설치. 기본 분석 모드로 동작합니다.";
    }

    // ────────────────────────────────────────────────────────────────────
    // 1. 미분석 문장만 분석 (한 번 분석된 문장은 재분석 안 함)
    // ────────────────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        IsLoading = true;
        StatusText = "미분석 번역 기록을 불러오는 중...";

        try
        {
            // IsAnalyzed = 0 인 레코드만 가져옴
            var records = await Task.Run(() =>
                App.Database.GetUnanalyzedTranslationsAsync(limit: 1000).GetAwaiter().GetResult());

            if (records.Count == 0)
            {
                StatusText = "새로 분석할 번역 기록이 없습니다. (이미 모두 분석됨)";
                return;
            }

            StatusText = $"NLP 분석 중... (새 문장 {records.Count}개)";

            List<WordEntry> words;
            if (_nlp.IsAvailable)
                words = await _nlp.AnalyzeSentencesAsync(records.Select(r => r.OriginalText));
            else
                words = SimpleFrequencyCount(records.Select(r => r.OriginalText));

            // DB에 단어 저장
            foreach (var w in words)
            {
                var example = records.FirstOrDefault(r =>
                    r.OriginalText.Contains(w.ExampleSentence, StringComparison.OrdinalIgnoreCase));
                w.ExampleTranslated = example?.Translated;
                await App.Database.UpsertWordAsync(w, example?.Id);
            }

            // 분석 완료 표시 → 재분석 방지
            await App.Database.MarkAnalyzedAsync(records.Select(r => r.Id));

            // 단어장 UI 갱신
            await LoadWordsFromDbAsync();
            StatusText = $"✅ {words.Count}개 단어 분석 완료  (문장 {records.Count}개 처리됨)";
        }
        catch (Exception ex)
        {
            StatusText = $"오류: {ex.Message}";
        }
        finally { IsLoading = false; }
    }

    // ────────────────────────────────────────────────────────────────────
    // 2. DB에서 단어장 로드 (우선순위 = UserScore 낮은 단어 먼저)
    // ────────────────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task LoadWordsFromDbAsync()
    {
        IsLoading = true;
        try
        {
            var data = await Task.Run(() => App.Database.GetWordEntriesAsync().GetAwaiter().GetResult());
            Words.Clear();
            foreach (var w in data) Words.Add(w);
            StatusText = $"📚 {Words.Count}개 단어 로드됨 (👎 어려운 단어 우선)";
        }
        finally { IsLoading = false; }
    }

    // ────────────────────────────────────────────────────────────────────
    // 3. 단어장 평가 (👍 / 👎)
    // ────────────────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task RateWordAsync(WordEntry word)
    {
        await RateWord(word, thumbsUp: true);
    }

    [RelayCommand]
    private async Task DislikeWordAsync(WordEntry word)
    {
        await RateWord(word, thumbsUp: false);
    }

    [RelayCommand]
    private async Task DeleteWordAsync(WordEntry word)
    {
        if (word == null) return;
        await App.Database.DeleteWordAsync(word.Id);
        Words.Remove(word);
    }
    private async Task RateWord(WordEntry word, bool thumbsUp)
    {
        await App.Database.RateWordAsync(word.Id, thumbsUp);
        if (thumbsUp) word.ThumbsUp++;
        else word.ThumbsDown++;
        var index = Words.IndexOf(word);
        if (index >= 0)
        {
            Words.RemoveAt(index);     // 1. 목록에서 제거 (이때 UI가 변경을 감지함)
            Words.Insert(index, word); // 2. 제자리에 다시 삽입 (변경된 점수와 색상으로 새로 그림)
        }
    }

    // ────────────────────────────────────────────────────────────────────
    // 4. 퀴즈 생성 — 사용자 평가 반영 (LearnPriority 낮은 단어 우선)
    // ────────────────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task GenerateQuizAsync()
    {
        if (Words.Count < 4)
        {
            StatusText = "퀴즈를 생성하려면 최소 4개 이상의 단어가 필요합니다.";
            return;
        }
        IsLoading = true;
        try
        {
            // LearnPriority 기준으로 '즁요한 단어(높은 UserScore)'를 퀴즈에 우선 반영
            // WeightedSample: LearnPriority 역수를 가중치로 확률적 샘플링
            var candidates = Words
                .OrderByDescending(w => w.LearnPriority)  // wnddygks 단어 먼저
                .Take(50)                         // 상위 50개에서 선택
                .ToList();

            var pool = candidates.Count >= 10 ? candidates : Words.ToList();

            List<QuizItem> items;
            if (_nlp.IsAvailable)
                items = await _nlp.GenerateQuizAsync(pool, 10);
            else
                items = GenerateFallbackQuiz(pool, Words.ToList(), 10);

            Quiz.Clear();
            foreach (var q in items) Quiz.Add(q);

            QuizTotal = Quiz.Count;
            QuizScore = 0;
            QuizFinished = false;
            CurrentQuizIndex = 0;
            CurrentQuiz = Quiz.FirstOrDefault();
            ActiveTab = 1;
            StatusText = $"📝 {Quiz.Count}개 퀴즈 생성됨  (낮은 평가 단어 우선)";
        }
        finally { IsLoading = false; }
    }

    // ────────────────────────────────────────────────────────────────────
    // 5. 퀴즈 답변 + 평가 자동 반영
    // ────────────────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task AnswerQuizAsync(string answer)
    {
        if (CurrentQuiz == null) return;

        bool correct = answer == CurrentQuiz.Correct;
        CurrentQuiz.UserAnswer = correct;

        // 퀴즈 정답 → 자동 👍, 오답 → 자동 👎 반영
        var word = Words.FirstOrDefault(w => w.Id == CurrentQuiz.WordId);
        if (word != null)
            await RateWord(word, thumbsUp: correct);

        if (correct) QuizScore++;

        CurrentQuizIndex++;
        if (CurrentQuizIndex < Quiz.Count)
            CurrentQuiz = Quiz[CurrentQuizIndex];
        else
        {
            QuizFinished = true;
            CurrentQuiz = null;
            StatusText = $"🏆 퀴즈 완료! {QuizScore}/{QuizTotal} 정답  (단어장 업데이트됨)";
        }
    }

    // ────────────────────────────────────────────────────────────────────
    // 퀴즈 항목의 👍👎 수동 평가 (퀴즈 완료 후 복습 화면 등)
    // ────────────────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task RateQuizItemAsync(QuizItem item)
    {
        var word = Words.FirstOrDefault(w => w.Id == item.WordId);
        if (word != null) await RateWord(word, thumbsUp: true);
    }

    [RelayCommand]
    private async Task DislikeQuizItemAsync(QuizItem item)
    {
        var word = Words.FirstOrDefault(w => w.Id == item.WordId);
        if (word != null) await RateWord(word, thumbsUp: false);
    }

    // ────────────────────────────────────────────────────────────────────
    // 폴백: Python 없을 때 순수 C# 빈도 분석
    // ────────────────────────────────────────────────────────────────────
    private static List<WordEntry> SimpleFrequencyCount(IEnumerable<string> sentences)
    {
        var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the","a","an","is","are","was","were","be","been","being",
            "have","has","had","do","does","did","will","would","could","should",
            "may","might","shall","can","of","in","to","for","on","at","by",
            "with","from","as","or","and","but","not","this","that","it","i","you",
            "he","she","we","they","what","which","who","how","when","where","if"
        };
        var freq = new Dictionary<string, (int count, string example)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sentences)
        {
            foreach (var w in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var clean = System.Text.RegularExpressions.Regex
                    .Replace(w, @"[^a-zA-Z]", "").ToLowerInvariant();
                if (clean.Length < 4 || stopWords.Contains(clean)) continue;
                if (!freq.ContainsKey(clean)) freq[clean] = (1, s);
                else freq[clean] = (freq[clean].count + 1, freq[clean].example);
            }
        }
        return freq.Where(kv => kv.Value.count > 1)
            .OrderByDescending(kv => kv.Value.count)
            .Select(kv => new WordEntry
            {
                Lemma = kv.Key,
                Pos = "WORD",
                Frequency = kv.Value.count,
                GdexScore = 0.5,
                ExampleSentence = kv.Value.example,
            }).ToList();
    }

    /// <summary>
    /// 폴백 퀴즈 생성 — 어려운 단어(LearnPriority 낮은 것) 우선 선택
    /// 오답 보기는 유사 빈도대의 단어로 구성해 난이도 조절
    /// </summary>
    private static List<QuizItem> GenerateFallbackQuiz(
        List<WordEntry> prioritized, List<WordEntry> allWords, int count)
    {
        var rng = new Random();
        var pool = prioritized.Count >= count ? prioritized : allWords;
        var items = pool.Take(count).ToList();

        return items.Select(w =>
        {
            // 오답: 비슷한 빈도대의 단어로 구성
            var wrong = allWords
                .Where(x => x.Lemma != w.Lemma)
                .OrderBy(x => Math.Abs(x.Frequency - w.Frequency))
                .Take(6)
                .OrderBy(_ => rng.Next())
                .Take(3)
                .Select(x => x.Lemma)
                .ToList();
            wrong.Add(w.Lemma);
            wrong = wrong.OrderBy(_ => rng.Next()).ToList();

            return new QuizItem
            {
                WordId = w.Id,
                Question = "다음 문장에서 빈칸에 알맞은 단어는?",
                Sentence = w.ExampleSentence.Replace(
                    w.Lemma, "_____", StringComparison.OrdinalIgnoreCase),
                Correct = w.Lemma,
                Choices = wrong,
                Pos = w.Pos
            };
        }).ToList();
    }
}
