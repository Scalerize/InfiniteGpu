"""English IPA input for VITS tokenizers that request en-US phonemization.

Load the unmodified CMUdict data next to this module. Only the current request's
words are retained in memory. Models with their own text vocabulary bypass this.
"""
import re
import unicodedata
from pathlib import Path

PHONES = {
    "AA": "ɑː", "AE": "æ", "AH": "ʌ", "AO": "ɔː", "AW": "aʊ", "AY": "aɪ", "B": "b",
    "CH": "tʃ", "D": "d", "DH": "ð", "EH": "ɛ", "ER": "ɜːɹ", "EY": "eɪ", "F": "f",
    "G": "ɡ", "HH": "h", "IH": "ɪ", "IY": "iː", "JH": "dʒ", "K": "k", "L": "l",
    "M": "m", "N": "n", "NG": "ŋ", "OW": "oʊ", "OY": "ɔɪ", "P": "p", "R": "ɹ",
    "S": "s", "SH": "ʃ", "T": "t", "TH": "θ", "UH": "ʊ", "UW": "uː", "V": "v",
    "W": "w", "Y": "j", "Z": "z", "ZH": "ʒ",
}
UNSTRESSED = {"AH0": "ə", "ER0": "ɚ", "IY0": "i", "UW0": "u"}
WEAK = {"a": "ə", "an": "ən", "the": "ðə", "of": "əv", "to": "tə", "and": "ænd", "for": "fɔːɹ",
        "i": "aɪ", "is": "ɪz", "in": "ɪn", "on": "ɑːn", "at": "æt", "it": "ɪt"}
LETTERS = dict(zip("abcdefghijklmnopqrstuvwxyz",
                   "eɪ biː siː diː iː ɛf dʒiː eɪtʃ aɪ dʒeɪ keɪ ɛl ɛm ɛn oʊ piː kjuː ɑːɹ ɛs tiː "
                   "juː viː dʌbəljuː ɛks waɪ ziː".split()))
SMALL = ("zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen "
         "fifteen sixteen seventeen eighteen nineteen").split()
TENS = "zero ten twenty thirty forty fifty sixty seventy eighty ninety".split()
EXPAND = {"&": " and ", "%": " percent ", "+": " plus ", "=": " equals ", "@": " at "}
TOKEN = re.compile(r"[A-Za-z]+(?:'[A-Za-z]+)*|[0-9]+(?:\.[0-9]+)?|[,.;:!?]")


def cardinal(number):
    if number < 20:
        return [SMALL[number]]
    if number < 100:
        return [TENS[number // 10]] + (cardinal(number % 10) if number % 10 else [])
    for size, name in ((10**9, "billion"), (10**6, "million"), (1000, "thousand"), (100, "hundred")):
        if number >= size:
            return cardinal(number // size) + [name] + (cardinal(number % size) if number % size else [])


def words(text):
    text = unicodedata.normalize("NFKD", text.replace("’", "'"))
    text = "".join(c for c in text if not unicodedata.combining(c))
    text = re.sub(r"(?<=[a-z])(?=[A-Z])", " ", text)
    text = re.sub(r"(?<=\d),(?=\d\d\d\b)", "", text)
    for symbol, expansion in EXPAND.items():
        text = text.replace(symbol, expansion)
    for token in TOKEN.findall(text):
        if not token[0].isdigit():
            yield token
            continue
        whole, _, fraction = token.partition(".")
        if len(whole) > 12 or whole.startswith("0"):
            yield from (SMALL[int(c)] for c in whole)
        else:
            yield from cardinal(int(whole))
        if fraction:
            yield "point"
            yield from (SMALL[int(c)] for c in fraction)


def phoneme(code):
    if code in UNSTRESSED:
        return UNSTRESSED[code]
    stress = {"1": "ˈ", "2": "ˌ"}.get(code[-1], "")
    return stress + PHONES[code.rstrip("012")]


def pronounce(text, dictionary=Path(__file__).with_name("cmudict.dict")):
    tokens = list(words(text))
    wanted = {token.lower() for token in tokens if token[0].isalpha()}
    if not wanted or len(tokens) > 800:
        raise ValueError("unsupported utterance")
    lexicon = dict(WEAK)
    with dictionary.open(encoding="utf-8") as file:
        for line in file:
            word, _, phones = line.partition(" ")
            if word in wanted and word not in lexicon:
                lexicon[word] = "".join(phoneme(c) for c in phones.split("#", 1)[0].split())
    parts = []
    for token in tokens:
        if not token[0].isalpha():
            if parts:
                parts[-1] += token
            continue
        word = token.lower()
        # Spell unfamiliar names and initialisms instead of silently dropping them.
        if word in lexicon and not (token.isupper() and 2 <= len(token) <= 4 and word not in WEAK):
            parts.append(lexicon[word])
        else:
            parts.extend(LETTERS[c] for c in word if c in LETTERS)
    result = " ".join(parts)
    if not result or len(result) > 4096:
        raise ValueError("invalid phoneme count")
    return result
