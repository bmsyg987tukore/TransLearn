"""
TransLearn NLP Analyzer — PyInstaller 단독 실행 버전
Usage:
    nlp_analyzer.exe analyze  < sentences_json
    nlp_analyzer.exe quiz N   < word_entries_json
"""
import sys
import json
import re
import os
import random
from collections import Counter

# PyInstaller 번들 내에서 spaCy 모델 경로를 찾기 위한 처리
def _get_base_path():
    """PyInstaller 번들이면 _MEIPASS, 아니면 스크립트 디렉토리 반환"""
    if getattr(sys, 'frozen', False):
        return sys._MEIPASS
    return os.path.dirname(os.path.abspath(__file__))

BASE_PATH = _get_base_path()

# spaCy 초기화 (번들된 모델 우선, 없으면 폴백)
SPACY_AVAILABLE = False
nlp = None

try:
    import spacy
    # PyInstaller 번들 내 모델 경로 시도
    model_path = os.path.join(BASE_PATH, "en_core_web_sm")
    if os.path.exists(model_path):
        nlp = spacy.load(model_path)
    else:
        nlp = spacy.load("en_core_web_sm")
    SPACY_AVAILABLE = True
except Exception as e:
    sys.stderr.write(f"[NLP] spaCy load failed: {e}\n")
    SPACY_AVAILABLE = False

STOPWORDS = nlp.Defaults.stop_words if SPACY_AVAILABLE and nlp else set()
TARGET_POS = {"NOUN", "VERB", "ADJ", "ADV"}


# ── GDEX 점수 ────────────────────────────────────────────────────────────
def compute_gdex(doc) -> float:
    tokens = [t for t in doc if not t.is_punct and not t.is_space]
    n = len(tokens)
    if n == 0:
        return 0.0
    length_score     = max(0.0, 1.0 - abs(n - 18) / 20.0)
    stop_ratio       = sum(1 for t in tokens if t.lemma_.lower() in STOPWORDS) / n
    stop_score       = 1.0 - stop_ratio
    clause_count     = sum(1 for t in doc if t.dep_ in ("advcl", "relcl", "ccomp", "xcomp"))
    complexity_score = max(0.0, 1.0 - clause_count * 0.2)
    return round(length_score * 0.4 + stop_score * 0.3 + complexity_score * 0.3, 4)


# ── 문장 분석 ────────────────────────────────────────────────────────────
def analyze_sentences(sentences: list) -> list:
    if not sentences:
        return []
    if not SPACY_AVAILABLE:
        return simple_frequency(sentences)

    try:
        docs = list(nlp.pipe(sentences, batch_size=32))
    except Exception as e:
        sys.stderr.write(f"[NLP] pipe error: {e}\n")
        return simple_frequency(sentences)

    word_freq: Counter = Counter()
    word_best: dict    = {}

    for doc, sent in zip(docs, sentences):
        gdex = compute_gdex(doc)
        for token in doc:
            if (token.pos_ not in TARGET_POS
                    or token.lemma_.lower() in STOPWORDS
                    or len(token.lemma_) < 3
                    or not token.is_alpha):
                continue
            lemma = token.lemma_.lower()
            word_freq[lemma] += 1
            if lemma not in word_best or gdex > word_best[lemma][1]:
                word_best[lemma] = (token.pos_, gdex, sent)

    results = [
        {
            "lemma":            lemma,
            "pos":              word_best[lemma][0],
            "frequency":        freq,
            "gdex_score":       word_best[lemma][1],
            "example_sentence": word_best[lemma][2],
        }
        for lemma, freq in word_freq.most_common()
        if lemma in word_best
    ]
    sys.stderr.write(f"[NLP] analyzed {len(sentences)} sentences → {len(results)} words (spaCy={SPACY_AVAILABLE})\n")
    return results


# ── 단순 빈도 폴백 ────────────────────────────────────────────────────────
def simple_frequency(sentences: list) -> list:
    stops = {
        "the","a","an","is","are","was","were","be","been","being","have","has",
        "had","do","does","did","will","would","could","should","may","might","can",
        "of","in","to","for","on","at","by","with","from","as","or","and","but",
        "not","this","that","it","i","you","he","she","we","they","what","which",
        "who","just","also","very","so","up","my","your","its","get","got","all",
        "one","two","more","than","then","into","about","over","after","before"
    }
    freq: Counter = Counter()
    examples: dict = {}
    for s in sentences:
        for w in re.split(r"[\s]+", s):
            clean = re.sub(r"[^a-zA-Z'-]", "", w).strip("-'").lower()
            if len(clean) < 3 or clean in stops:
                continue
            freq[clean] += 1
            if clean not in examples:
                examples[clean] = s

    results = [
        {
            "lemma":            w,
            "pos":              "WORD",
            "frequency":        c,
            "gdex_score":       min(1.0, 0.3 + c * 0.05),
            "example_sentence": examples.get(w, ""),
        }
        for w, c in freq.most_common()
    ]
    sys.stderr.write(f"[NLP] simple_frequency: {len(sentences)} sentences → {len(results)} words\n")
    return results


# ── 퀴즈 생성 ────────────────────────────────────────────────────────────
def generate_quiz(entries: list, count: int = 10) -> list:
    if len(entries) < 4:
        return []
    random.shuffle(entries)
    sample  = entries[:min(count, len(entries))]
    quizzes = []
    for entry in sample:
        others      = [e["lemma"] for e in entries if e["lemma"] != entry["lemma"]]
        distractors = random.sample(others, min(3, len(others)))
        choices     = distractors + [entry["lemma"]]
        random.shuffle(choices)
        sentence = entry.get("example_sentence", "")
        blanked  = re.sub(
            re.escape(entry["lemma"]), "_____", sentence, count=1, flags=re.IGNORECASE
        ) if sentence else f"_____ ({entry['lemma']})"
        quizzes.append({
            "word_id":  entry.get("word_id", 0),
            "question": "다음 문장에서 빈칸에 알맞은 단어는?",
            "sentence": blanked,
            "correct":  entry["lemma"],
            "choices":  choices,
            "pos":      entry.get("pos", ""),
        })
    sys.stderr.write(f"[NLP] generated {len(quizzes)} quiz items\n")
    return quizzes


# ── 진입점 ───────────────────────────────────────────────────────────────
if __name__ == "__main__":
    # stdout을 UTF-8로 강제 (Windows 콘솔 인코딩 문제 방지)
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")

    if len(sys.argv) < 2:
        print("[]")
        sys.exit(0)

    command   = sys.argv[1]
    raw_input = sys.stdin.read().strip()

    if not raw_input:
        sys.stderr.write("[NLP] Empty stdin\n")
        print("[]")
        sys.exit(0)

    try:
        data = json.loads(raw_input)
    except json.JSONDecodeError as e:
        sys.stderr.write(f"[NLP] JSON error: {e}\n")
        print("[]")
        sys.exit(1)

    if not isinstance(data, list):
        print("[]")
        sys.exit(0)

    if command == "analyze":
        print(json.dumps(analyze_sentences(data), ensure_ascii=False))
    elif command == "quiz":
        count = int(sys.argv[2]) if len(sys.argv) > 2 else 10
        print(json.dumps(generate_quiz(data, count), ensure_ascii=False))
    else:
        print("[]")
