"""Build the runtime compatibility table from the pinned package, without importing model code."""
import ast
import json
from pathlib import Path
import sys

TASKS = {
    "text-generation": ["CAUSAL_LM"],
    "text-classification": ["SEQUENCE_CLASSIFICATION"],
    "token-classification": ["TOKEN_CLASSIFICATION"],
    "question-answering": ["QUESTION_ANSWERING"],
    "fill-mask": ["MASKED_LM"],
    "feature-extraction": ["TEXT_ENCODING", "SEQUENCE_CLASSIFICATION", "MASKED_LM", "CAUSAL_LM"],
    "sentence-similarity": ["TEXT_ENCODING", "SEQUENCE_CLASSIFICATION", "MASKED_LM"],
    "text2text-generation": ["SEQ_TO_SEQ_CAUSAL_LM"],
    "zero-shot-classification": ["SEQUENCE_CLASSIFICATION"],
    "image-classification": ["IMAGE_CLASSIFICATION"],
    "image-feature-extraction": ["IMAGE"],
    "object-detection": ["OBJECT_DETECTION"],
    "image-segmentation": ["UNIVERSAL_SEGMENTATION", "SEMANTIC_SEGMENTATION", "INSTANCE_SEGMENTATION"],
    "depth-estimation": ["DEPTH_ESTIMATION"],
    "image-text-to-text": ["IMAGE_TEXT_TO_TEXT"],
    "visual-question-answering": ["VISUAL_QUESTION_ANSWERING"],
    "document-question-answering": ["DOCUMENT_QUESTION_ANSWERING"],
    "audio-classification": ["AUDIO_CLASSIFICATION"],
    "automatic-speech-recognition": ["SPEECH_SEQ_2_SEQ", "CTC", "TDT"],
    "text-to-audio": ["TEXT_TO_WAVEFORM"],
    "zero-shot-image-classification": ["ZERO_SHOT_IMAGE_CLASSIFICATION"],
    "zero-shot-object-detection": ["ZERO_SHOT_OBJECT_DETECTION"],
}
root = Path(sys.argv[1]) / "Lib/site-packages/transformers"
modeling = ast.parse((root / "models/auto/modeling_auto.py").read_text(encoding="utf-8"))
mappings = {}
for stmt in modeling.body:
    if isinstance(stmt, ast.Assign) and isinstance(stmt.targets[0], ast.Name):
        name = stmt.targets[0].id
        if (name == "MODEL_MAPPING_NAMES" or name.startswith("MODEL_FOR_") and name.endswith("_MAPPING_NAMES")) \
                and isinstance(stmt.value, ast.Call):
            mappings[name.removesuffix("_MAPPING_NAMES").removeprefix("MODEL_FOR_")] = {
                pair.elts[0].value for pair in stmt.value.args[0].elts if isinstance(pair, ast.Tuple)}
catalog = {task: set.union(*(mappings[name] for name in names)) for task, names in TASKS.items()}
# The generic multimodal mapping also contains speech-only models. Keep only
# additional families whose processors accept images and can return text.
catalog["image-text-to-text"] |= mappings["MULTIMODAL_LM"] & {"phi4_multimodal", "qwen3_omni_moe"}
catalog["zero-shot-audio-classification"] = mappings["MODEL"] & {"clap"}
# TextToAudioPipeline takes tuple[0], the generated text IDs for Qwen3 Omni.
catalog["text-to-audio"].discard("qwen3_omni_moe")
for task, models in catalog.items():
    # LayoutLMv2 requires Detectron2. LayoutLMv3 requires document boxes.
    # Qwen2.5 Omni requires a separate spk_dict.pt even for text-only output.
    excluded = {"layoutlmv2", "qwen2_5_omni"}
    if task != "document-question-answering":
        excluded.add("layoutlmv3")
    catalog[task] = sorted(models - excluded)

# AutoModel mappings include old tasks whose pipeline() entry was removed.
# Every such task needs a direct adapter in worker.py.
registry = ast.parse((root / "pipelines/__init__.py").read_text(encoding="utf-8"))
registered = next({key.value for key in stmt.value.keys} for stmt in registry.body
                  if isinstance(stmt, ast.Assign) and isinstance(stmt.targets[0], ast.Name)
                  and stmt.targets[0].id == "SUPPORTED_TASKS")
direct = {"text-generation", "image-text-to-text", "text2text-generation", "question-answering",
          "feature-extraction", "sentence-similarity", "visual-question-answering", "document-question-answering"}
missing = catalog.keys() - registered - direct
if missing or not all(catalog.values()):
    raise ValueError(f"Missing adapter or empty model mapping: {missing}")
output = Path(sys.argv[2])
output.write_text("// Generated from Transformers 5.27.1 AutoModel mappings by desktop/InfiniteGPU.Pipelines/catalog.py\n"
    "namespace InfiniteGPU.Compute.Hub;\n\npublic static class PipelineCatalog\n{\n"
    "    public static bool Supports(string task, string model) => task switch\n    {\n" +
    "".join(f'        "{name}" => model is ' + ' or '.join(json.dumps(m) for m in entries) + ',\n'
             for name, entries in catalog.items()) +
    "        _ => false\n    };\n}\n", encoding="utf-8")
print("Tasks", len(catalog), "architecture identifiers", len(set.union(*(set(v) for v in catalog.values()))))
