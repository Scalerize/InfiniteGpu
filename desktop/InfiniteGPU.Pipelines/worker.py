"""Single-request offline Transformers worker. The desktop stages only the pinned model and input files."""
import ctypes
from dataclasses import dataclass
import io
import json
import os
from pathlib import Path
import sys
import time

def require_sandbox():
    import ctypes.wintypes as wt
    token = wt.HANDLE()
    current = ctypes.windll.kernel32.GetCurrentProcess
    current.restype = wt.HANDLE
    adv = ctypes.windll.advapi32
    if not adv.OpenProcessToken(wt.HANDLE(current()), 8, ctypes.byref(token)):
        raise PermissionError("token")
    try:
        for index, expected in ((29, 1), (30, 0)):
            values = (wt.DWORD * 1024)()
            size = wt.DWORD()
            if not adv.GetTokenInformation(token, index, values, ctypes.sizeof(values), ctypes.byref(size)) or values[0] != expected:
                raise PermissionError("isolation")
    finally:
        ctypes.windll.kernel32.CloseHandle(token)
    inside = wt.BOOL()
    if not ctypes.windll.kernel32.IsProcessInJob(wt.HANDLE(current()), None, ctypes.byref(inside)) or not inside.value:
        raise PermissionError("memory budget")

def prepare(root, threads):
    cache = str(root / "cache")
    os.environ.update({
        "HF_HOME": cache, "HF_HUB_OFFLINE": "1", "HF_DATASETS_OFFLINE": "1",
        "TRANSFORMERS_OFFLINE": "1", "HF_HUB_DISABLE_TELEMETRY": "1", "HF_HUB_DISABLE_PROGRESS_BARS": "1",
        "HF_HUB_DISABLE_IMPLICIT_TOKEN": "1", "HF_ENABLE_PARALLEL_LOADING": "false",
        "NUMEXPR_MAX_THREADS": str(threads), "OMP_NUM_THREADS": str(threads), "MKL_NUM_THREADS": str(threads),
        "TOKENIZERS_PARALLELISM": "false", "TORCH_HOME": cache, "TORCHDYNAMO_DISABLE": "1",
        "HOME": str(root), "USERPROFILE": str(root), "TRANSFORMERS_VERBOSITY": "error",
        "USERNAME": "worker", "TORCHINDUCTOR_CACHE_DIR": str(root / "inductor"),
    })
    import torch
    torch.set_num_threads(threads)
    torch.set_num_interop_threads(1)
    torch.manual_seed(0)
    torch.set_grad_enabled(False)

@dataclass(frozen=True)
class Limits:
    # Compatibility defaults for jobs queued before the API supplied a limits snapshot.
    maxAudioMiB: int = 32
    maxWordBoxesBytes: int = 65536
    maxAudioInputSeconds: int = 120
    maxAudioOutputSeconds: int = 180
    minSampleRateHz: int = 8000
    maxSampleRateHz: int = 96000
    maxImagePixels: int = 16000000
    maxImageSide: int = 1536
    maxEmbeddingTokens: int = 512
    maxQuestionTokens: int = 512
    maxDocumentTokens: int = 512
    maxDocumentWindows: int = 16
    maxWordBoxes: int = 512
    maxWordBytes: int = 128
    maxOutputMiB: int = 32

def load_image(root, limits=Limits()):
    import warnings
    from PIL import Image, ImageOps
    Image.MAX_IMAGE_PIXELS = limits.maxImagePixels
    with warnings.catch_warnings(), Image.open(root / "input.image", formats=["JPEG", "PNG", "WEBP"]) as image:
        warnings.simplefilter("error", Image.DecompressionBombWarning)
        if image.width * image.height > Image.MAX_IMAGE_PIXELS:
            raise ValueError("resolution")
        image.thumbnail((limits.maxImageSide, limits.maxImageSide))
        return ImageOps.exif_transpose(image).convert("RGB")

def load_audio(root, sample_rate, limits=Limits()):
    import numpy as np
    from scipy.io import wavfile
    from scipy.signal import resample_poly
    from math import gcd
    path = root / "input.audio"
    if not 0 < path.stat().st_size <= limits.maxAudioMiB << 20:
        raise ValueError("audio size")
    rate, raw = wavfile.read(path)
    if not limits.minSampleRateHz <= rate <= limits.maxSampleRateHz or not 0 < raw.shape[0] <= limits.maxAudioInputSeconds * rate or \
            raw.ndim not in (1, 2) or raw.ndim == 2 and raw.shape[1] not in (1, 2):
        raise ValueError("audio")
    samples = raw.astype(np.float32, copy=False)
    if raw.dtype.kind == "u":
        samples = (samples - 128) / 128
    elif raw.dtype.kind == "i":
        # scipy.io.wavfile left-justifies PCM24 in int32.
        samples /= float(1 << (raw.dtype.itemsize * 8 - 1))
    if samples.ndim == 2:
        samples = samples.mean(axis=1)
    if not np.isfinite(samples).all() or not limits.minSampleRateHz <= sample_rate <= limits.maxSampleRateHz:
        raise ValueError("samples")
    factor = gcd(sample_rate, rate)
    return resample_poly(samples, sample_rate // factor, rate // factor)

def as_file(data, extension, limits=Limits()):
    import base64
    if not 0 < len(data) <= (limits.maxOutputMiB << 20):
        raise ValueError("binary budget")
    return {"format": extension, "binary": base64.b64encode(data).decode("ascii")}

def png(image, limits=Limits()):
    output = io.BytesIO()
    image.save(output, "PNG")
    return as_file(output.getvalue(), "png", limits)

def wav(samples, rate, limits=Limits()):
    import numpy as np
    import wave
    values = np.asarray(samples, dtype="float32").squeeze()
    if values.ndim != 1 or not limits.minSampleRateHz <= rate <= limits.maxSampleRateHz or len(values) > limits.maxAudioOutputSeconds * rate or not np.isfinite(values).all():
        raise ValueError("invalid wave")
    output = io.BytesIO()
    with wave.open(output, "wb") as stream:
        stream.setparams((1, 2, rate, 0, "NONE", "not compressed"))
        stream.writeframes(np.rint(np.clip(values, -1, 1) * 32768).clip(-32768, 32767).astype("<i2").tobytes())
    return as_file(output.getvalue(), "wav", limits)

def compatible_model(folder):
    config = json.loads((folder / "config.json").read_text(encoding="utf-8"))
    if config.get("quantization_config") or config.get("custom_pipelines"):
        raise ValueError("custom code")
    index = folder / "model.safetensors.index.json"
    if index.exists():
        for filename in set(json.loads(index.read_text(encoding="utf-8"))["weight_map"].values()):
            if not filename.endswith(".safetensors") or Path(filename).name != filename or ":" in filename \
                    or not (folder / filename).is_file():
                raise ValueError("bad shard")
    elif not (folder / "model.safetensors").is_file():
        raise ValueError("missing weights")
    return config

def serialize(value):
    if hasattr(value, "tolist"):
        return value.tolist()
    raise TypeError("unsupported result")

def visual_answer(model, processor, image, question, limit, limits=Limits()):
    arch = model.config.model_type
    text_config = getattr(model.config, "text_config", model.config)
    context = getattr(text_config, "max_position_embeddings", 512)
    decoder_only = arch == "blip-2" and not model.config.is_encoder_decoder
    max_length = min(context - min(limit, context // 2) if decoder_only else context, limits.maxQuestionTokens)
    if arch == "blip-2":
        if model.config.image_token_id is None or processor.num_query_tokens != model.config.num_query_tokens:
            raise ValueError("BLIP-2 image tokens")
        question = f"Question: {question} Answer:"
    inputs = processor(images=image, text=question, truncation=True, max_length=max_length, return_tensors="pt")
    count = inputs["input_ids"].shape[-1]
    if arch == "vilt":
        start = time.perf_counter()
        logits = model(**inputs).logits[0]
        seconds = time.perf_counter() - start
        label = int(logits.argmax())
        answer = {"answer": model.config.id2label[label], "score": float(logits[label].sigmoid())}
        return {"json": answer, "seconds": seconds, "inputUnits": count}

    # BLIP generates from a decoder start token, as does encoder-decoder BLIP-2.
    # Only decoder-only BLIP-2 includes the input tokens in the returned sequence.
    if arch == "blip-2" and int((inputs["input_ids"] == model.config.image_token_id).sum()) != model.config.num_query_tokens:
        raise ValueError("BLIP-2 image placeholders")
    prefix = count if decoder_only else 0
    budget = min(limit, context - max(1, prefix))
    if budget <= 0:
        raise ValueError("question exceeds context")
    start = time.perf_counter()
    generated = model.generate(**inputs, max_new_tokens=budget, do_sample=False, num_beams=1, use_cache=True)
    seconds = time.perf_counter() - start
    answer = processor.decode(generated[0, prefix:], skip_special_tokens=True).strip()
    if not answer:
        raise ValueError("empty answer")
    return {"json": {"answer": answer}, "seconds": seconds, "inputUnits": count,
            "outputUnits": min(budget, generated.shape[-1] - max(1, prefix))}

def document_words(items, limits=Limits()):
    if not isinstance(items, list) or not 1 <= len(items) <= limits.maxWordBoxes or \
            len(json.dumps(items, ensure_ascii=False, separators=(",", ":")).encode()) > limits.maxWordBoxesBytes:
        raise ValueError("word_boxes")
    words, boxes = [], []
    for item in items:
        if not isinstance(item, list) or len(item) != 2:
            raise ValueError("word and box")
        word, box = item
        if not isinstance(word, str) or not word.strip() or len(word.encode()) > limits.maxWordBytes:
            raise ValueError("word")
        if not isinstance(box, list) or len(box) != 4 or any(type(n) is not int or not 0 <= n <= 1000 for n in box) \
                or box[0] > box[2] or box[1] > box[3]:
            raise ValueError("box coordinates")
        words.append(word)
        boxes.append(box)
    return words, boxes

def document_answer(root, folder, model, question, document, local, limits=Limits()):
    import torch
    import transformers as hf
    words, boxes = document
    pixels = None
    if model.config.model_type == "layoutlmv3":
        # No OCR process is available in the sandbox. Never run the processor's
        # default Tesseract path, even when the checkpoint enables it.
        processor = hf.AutoProcessor.from_pretrained(folder, **local, apply_ocr=False)
        pixels = processor.image_processor(images=load_image(root, limits), apply_ocr=False, return_tensors="pt")
        pixels = pixels["pixel_values"].to(dtype=model.dtype)
        tokenizer = processor.tokenizer
        fields = dict(text=question, text_pair=words, boxes=boxes)
    else:
        tokenizer = hf.AutoTokenizer.from_pretrained(folder, **local)
        fields = dict(text=question.split(), text_pair=words, is_split_into_words=True)
    # Reserve room for separators and overlap. Rust tokenizers require stride
    # to be strictly shorter than the available document window.
    context = min(limits.maxDocumentTokens, tokenizer.model_max_length, model.config.max_position_embeddings)
    if pixels is not None:
        context = min(context, model.config.max_position_embeddings - model.config.pad_token_id - 1)
    stride = min(64, context // 4)
    question_ids = tokenizer.backend_tokenizer.encode(fields["text"], is_pretokenized=pixels is None,
                                                     add_special_tokens=False).ids
    if len(question_ids) + stride + 8 > context:
        raise ValueError("question exceeds document context")
    tokens = tokenizer(**fields, truncation="only_second", max_length=context, stride=stride,
                       return_overflowing_tokens=True)
    if len(tokens.input_ids) > limits.maxDocumentWindows:
        raise ValueError("too many document windows")
    best, seconds = None, 0.0
    for i, ids in enumerate(tokens.input_ids):
        seq, indices = tokens.sequence_ids(i), tokens.word_ids(i)
        inputs = {k: torch.tensor([tokens[k][i]]) for k in ("input_ids", "attention_mask", "token_type_ids", "bbox")
                  if k in tokens}
        if pixels is not None:
            inputs["pixel_values"] = pixels
        else:
            inputs["bbox"] = torch.tensor([[
                boxes[word] if part == 1 else [1000 if token == tokenizer.sep_token_id else 0] * 4
                for token, part, word in zip(ids, seq, indices)
            ]])
        start = time.perf_counter()
        raw = model(**inputs)
        seconds += time.perf_counter() - start
        # LayoutLMv3 appends image patches to its logits. Only source words
        # may be selected, never the question, special tokens, or patches.
        starts, ends = raw.start_logits[0].tolist(), raw.end_logits[0].tolist()
        positions = [j for j, part in enumerate(seq) if part == 1 and indices[j] is not None]
        for j, left in enumerate(positions):
            right = max(positions[j:j + 15], key=ends.__getitem__)
            score = starts[left] + ends[right]
            if best is None or score > best[0]:
                best = (score, indices[left], indices[right])
    if best is None:
        raise ValueError("no document answer")
    _, begin, end = best
    return {"seconds": seconds, "json": {"answer": " ".join(words[begin:end + 1]), "start": begin, "end": end}}

def run(root, model_path, request):
    limits = Limits(**(request.get("limits") or {}))
    import torch
    import transformers as hf
    task, values = request["pipeline"], request["inputs"]
    config = compatible_model(model_path)
    local = dict(local_files_only=True, trust_remote_code=False)
    weights = dict(**local, use_safetensors=True, dtype="auto", attn_implementation="eager")
    limit = min(8192, max(1, int(request.get("maxNewTokens", 128))))
    prompt = values.get("prompt", "")
    text = values.get("text", "")
    result = {}
    if task in ("visual-question-answering", "document-question-answering"):
        visual = task == "visual-question-answering"
        heads = ({"vilt": "ViltForQuestionAnswering", "blip": "BlipForQuestionAnswering",
                  "blip-2": "Blip2ForConditionalGeneration"} if visual else
                 {"layoutlm": "LayoutLMForQuestionAnswering", "layoutlmv3": "LayoutLMv3ForQuestionAnswering"})
        head = heads.get(config.get("model_type"))
        # Loading a captioning or classification checkpoint as QA can leave
        # randomly initialized prediction layers and give meaningless answers.
        architectures = config.get("architectures")
        if not head or architectures and (not isinstance(architectures, list) or head not in architectures):
            raise ValueError("incompatible question-answering checkpoint")
        document = None if visual else document_words(values.get("word_boxes"), limits)
        loader = hf.AutoModelForVisualQuestionAnswering if visual else hf.AutoModelForDocumentQuestionAnswering
        model, report = loader.from_pretrained(model_path, **weights, output_loading_info=True)
        if report["missing_keys"] or report["mismatched_keys"] or report["error_msgs"]:
            raise ValueError("incomplete question-answering checkpoint")
        model.eval()
        if visual:
            processor = hf.AutoProcessor.from_pretrained(model_path, **local)
            result = visual_answer(model, processor, load_image(root, limits), values["question"], limit, limits)
        else:
            result = document_answer(root, model_path, model, values["question"], document, local, limits)
        return dict(ok=True, **result)
    if task in ("text-generation", "image-text-to-text", "text2text-generation"):
        vision = task == "image-text-to-text"
        if vision:
            processor = hf.AutoProcessor.from_pretrained(model_path, **local)
            if config.get("model_type") == "idefics3":
                processor.image_processor.do_image_splitting = False
            model = hf.AutoModelForMultimodalLM.from_pretrained(model_path, **weights).eval()
            image = load_image(root, limits) if "image" in values else None
            if getattr(processor, "chat_template", None):
                content = ([{"type": "image"}] if image else []) + [
                    {"type": "text", "text": prompt or "Describe this image."}]
                prompt = processor.apply_chat_template([{"role": "user", "content": content}],
                                                       add_generation_prompt=True, tokenize=False)
            inputs = processor(text=prompt or None, images=image, return_tensors="pt")
            decoder = processor
        else:
            decoder = hf.AutoTokenizer.from_pretrained(model_path, **local)
            source = hf.AutoModelForSeq2SeqLM if task == "text2text-generation" else hf.AutoModelForCausalLM
            model = source.from_pretrained(model_path, **weights).eval()
            inputs = decoder(prompt or text, return_tensors="pt", return_token_type_ids=False)
        start = time.perf_counter()
        token_count = inputs["input_ids"].shape[-1] if "input_ids" in inputs else 1
        if vision and config.get("model_type") == "qwen3_omni_moe":
            # Omni defaults to text and speech and ignores generic max_new_tokens.
            generated = model.generate(**inputs, generation_mode="text", thinker_max_new_tokens=limit,
                                       thinker_do_sample=False, thinker_num_beams=1, thinker_use_cache=True)
        else:
            generated = model.generate(**inputs, max_new_tokens=limit, do_sample=False, num_beams=1, use_cache=True)
        prefix = 0 if model.config.is_encoder_decoder else token_count
        if task == "text2text-generation" and model.config.is_encoder_decoder:
            # Seq2seq generate returns the initial decoder token in addition to the newly generated IDs.
            prefix = 1
        if vision and config.get("model_type") == "blip":
            # BLIP removes the prompt's final separator before generation.
            prefix = max(1, token_count - 1)
        suffix = generated[0, prefix:]
        seconds = time.perf_counter() - start
        result.update(text=decoder.decode(suffix, skip_special_tokens=True), inputUnits=token_count,
                      outputUnits=min(limit, len(suffix)))
    elif task in ("feature-extraction", "sentence-similarity", "question-answering"):
        tokenizer = hf.AutoTokenizer.from_pretrained(model_path, **local)
        cls = hf.AutoModelForQuestionAnswering if task == "question-answering" else hf.AutoModel
        model = cls.from_pretrained(model_path, **weights).eval()
        # Never pass a model more positions than its tokenizer and encoder can represent.
        window = min(tokenizer.model_max_length, getattr(model.config, "max_position_embeddings", 512))
        if task == "question-answering":
            tokens = tokenizer(values["question"], values["context"], return_tensors="pt", truncation=True,
                               max_length=min(window, limits.maxQuestionTokens))
        else:
            tokens = tokenizer([text, values["other"]] if "other" in values else [text],
                               padding=True, truncation=True, return_tensors="pt", max_length=min(window, limits.maxEmbeddingTokens))
        start = time.perf_counter()
        raw = model(**tokens)
        if task == "question-answering":
            begin = int(raw.start_logits[0].argmax())
            end = begin + int(raw.end_logits[0, begin:begin + 64].argmax()) + 1
            payload = {"answer": tokenizer.decode(tokens["input_ids"][0, begin:end], skip_special_tokens=True)}
        else:
            mask = tokens.attention_mask.unsqueeze(-1).float()
            embeddings = torch.nn.functional.normalize((raw.last_hidden_state * mask).sum(1) / mask.sum(1), dim=1)
            payload = embeddings[0].tolist() if task == "feature-extraction" else {"score": float(embeddings[0] @ embeddings[1])}
        seconds = time.perf_counter() - start
        result["json"] = payload
    else:
        pipeline = hf.pipeline(task=task, model=str(model_path), device=-1, trust_remote_code=False,
                               model_kwargs={"use_safetensors": True})
        if task == "text-to-audio" and config.get("model_type") == "vits" and \
                getattr(pipeline.tokenizer, "phonemize", False):
            from infinitegpu_voice import pronounce
            text = pronounce(text)
            pipeline.tokenizer.phonemize = False
        if "image" in values:
            data = load_image(root, limits)
        elif "audio" in values:
            data = load_audio(root, int(pipeline.feature_extractor.sampling_rate), limits)
        else:
            data = text
        kwargs = {}
        if "labels" in values:
            kwargs["candidate_labels"] = values["labels"]
        if task == "automatic-speech-recognition" and config.get("model_type") == "parakeet_tdt":
            # Some TDT checkpoints omit generation_config.json. The transducer
            # starts at a blank and duration logits are not vocabulary tokens.
            generation = pipeline.model.generation_config
            settings = pipeline.model.config
            if generation.decoder_start_token_id is None:
                kwargs["decoder_start_token_id"] = settings.blank_token_id
            if generation.suppress_tokens is None:
                kwargs["suppress_tokens"] = list(range(settings.vocab_size, settings.vocab_size + len(settings.durations)))
        start = time.perf_counter()
        generated = pipeline(data, **kwargs)
        seconds = time.perf_counter() - start
        if task == "automatic-speech-recognition":
            result["text"] = generated["text"]
        elif task == "text-to-audio":
            result.update(wav(generated["audio"], int(generated["sampling_rate"]), limits))
        elif task == "image-segmentation":
            if not generated:
                raise ValueError("no mask")
            result.update(png(generated[0]["mask"], limits))
        elif task == "depth-estimation":
            result.update(png(generated["depth"], limits))
        else:
            result["json"] = generated
    result.update(seconds=seconds, ok=True)
    return result

def main():
    if sys.argv[1:] != ["--pipe"]:
        raise PermissionError("pipe")
    require_sandbox()
    root = Path(os.environ["TEMP"])
    raw = sys.stdin.buffer.readline((64 << 20) + 1)
    if not raw or len(raw) > 64 << 20:
        raise ValueError("request")
    request = json.loads(raw)
    prepare(root, max(1, min(int(request["threads"]), 64)))
    result = run(root, root / "model", request)
    response = json.dumps(result, allow_nan=False, separators=(",", ":"), default=serialize).encode("ascii")
    output_bytes = Limits(**(request.get("limits") or {})).maxOutputMiB << 20
    if len(response) > max(46 << 20, 4 * ((output_bytes + 2) // 3) + 4096):
        raise ValueError("response")
    sys.stdout.buffer.write(response + b"\n")

if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        # Never echo model or input text to the provider's logs.
        sys.stdout.write(json.dumps({"ok": False, "error": type(error).__name__}) + "\n")
        sys.exit(1)
