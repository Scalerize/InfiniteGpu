"""Export a pinned Hugging Face BERT model plus a trainable sentiment regression head for CPU tests.

Downloads run only with --download. The loader accepts the pinned safetensors file, not pickle or custom code.
"""
from pathlib import Path
import argparse
import hashlib
import json
import os
import urllib.request

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["TOKENIZERS_PARALLELISM"] = "false"

import numpy as np
import onnx
from onnxruntime.training import artifacts
import torch
from torch import nn
from transformers import BertModel, BertTokenizerFast

MODEL = "google/bert_uncased_L-2_H-128_A-2"
REVISION = "30b0a37ccaaa32f332884b96992754e246e48c5f"
FILES = {
    "config.json": "508e1f01aae55d73355cbdd82609be2f43ba5a0d3428837adbe56cf8391f8b39",
    "vocab.txt": "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3",
    "model.safetensors": "7fb69ad9f6866d8983183c930e33828f326470bf6ad8bbb2ad4ed957a92e9414",
}


def verify_source(folder: Path, download: bool) -> None:
    folder.mkdir(parents=True, exist_ok=True)
    for name, digest in FILES.items():
        path = folder / name
        if not path.exists() and download:
            with urllib.request.urlopen(f"https://huggingface.co/{MODEL}/resolve/{REVISION}/{name}", timeout=90) as response:
                data = response.read(20 * 1024 * 1024)
            if hashlib.sha256(data).hexdigest() != digest:
                raise RuntimeError(f"Unverified model file {name}")
            path.write_bytes(data)
        if not path.is_file() or hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            raise RuntimeError(f"Missing or invalid {name}. Supply the pinned model or run with --download.")


class BertRegressor(nn.Module):
    def __init__(self, source: Path):
        super().__init__()
        self.encoder = BertModel.from_pretrained(
            source, local_files_only=True, use_safetensors=True,
            attn_implementation="eager", add_pooling_layer=False, trust_remote_code=False,
        )
        self.head = nn.Linear(self.encoder.config.hidden_size, 1)
        nn.init.zeros_(self.head.weight)
        nn.init.zeros_(self.head.bias)

    def forward(self, input_ids, attention_mask):
        hidden = self.encoder(input_ids=input_ids, attention_mask=attention_mask, return_dict=False)[0]
        mask = attention_mask.unsqueeze(-1).to(hidden.dtype)
        pooled = (hidden * mask).sum(dim=1) / mask.sum(dim=1)
        return self.head(pooled)


def phrases_and_targets(subjects: tuple[str, ...]) -> tuple[list[str], list[list[float]]]:
    adjectives = (("excellent", "terrible"), ("wonderful", "awful"), ("good", "bad"), ("lovely", "horrible"))
    phrases, targets = [], []
    for subject in subjects:
        for positive, negative in adjectives:
            for label, adjective in ((1.0, positive), (-1.0, negative)):
                phrases.append(f"The {subject} was {adjective}. I thought it was absolutely {adjective}.")
                targets.append([label])
    return phrases, targets


def validation(source: Path, output: Path, length: int) -> None:
    # Held-out subjects only. The sentiment words and pattern are intentionally shared with training.
    tokenizer = BertTokenizerFast(vocab_file=str(source / "vocab.txt"), do_lower_case=True)
    heldout, labels = phrases_and_targets(("book", "hotel", "bus", "concert", "cake", "pizza", "show", "bakery"))
    tokens = tokenizer(heldout, padding="max_length", max_length=length, truncation=True, return_tensors="np")
    tokens["input_ids"].astype("<i8").tofile(output / "validation_ids.bin")
    tokens["attention_mask"].astype("<i8").tofile(output / "validation_mask.bin")
    np.asarray(labels, dtype="<f4").tofile(output / "validation_target.bin")


def export(source: Path, output: Path, length: int) -> None:
    torch.set_num_threads(1)
    torch.manual_seed(7)
    output.mkdir(parents=True, exist_ok=True)
    model = BertRegressor(source).eval()
    tokenizer = BertTokenizerFast(vocab_file=str(source / "vocab.txt"), do_lower_case=True)
    phrases, targets = phrases_and_targets(("music", "restaurant", "story", "coffee", "meal", "flight", "service", "movie"))
    tokens = tokenizer(phrases, padding="max_length", max_length=length, truncation=True, return_tensors="pt")
    ids, mask = tokens["input_ids"], tokens["attention_mask"]
    name = output / "base.onnx"
    torch.onnx.export(
        model, (ids[:2], mask[:2]), name, export_params=True, opset_version=17,
        do_constant_folding=False, input_names=["input_ids", "attention_mask"], output_names=["score"],
        dynamic_axes={"input_ids": {0: "batch"}, "attention_mask": {0: "batch"}, "score": {0: "batch"}},
    )
    graph = onnx.load(name)
    # ORT's gradient builder uses both optional LayerNormalization outputs for backpropagation.
    for node in graph.graph.node:
        if node.op_type == "LayerNormalization" and len(node.output) == 1:
            node.output.extend([node.output[0] + "_mean", node.output[0] + "_inv_stddev"])
    onnx.checker.check_model(graph)
    params = [weight.name for weight in graph.graph.initializer]
    trainable = [key for key in params if key.startswith("head.") or ".layer.1.output.LayerNorm." in key]
    if len(trainable) != 4:
        raise RuntimeError(f"Expected classifier head and pretrained final LayerNorm parameters. Found {trainable}")
    artifacts.generate_artifacts(
        graph, requires_grad=trainable, frozen_params=[key for key in params if key not in trainable],
        loss=artifacts.LossType.MSELoss, optimizer=artifacts.OptimType.SGD, artifact_directory=output,
    )
    ids.numpy().astype("<i8").tofile(output / "ids.bin")
    mask.numpy().astype("<i8").tofile(output / "mask.bin")
    np.asarray(targets, dtype="<f4").tofile(output / "target.bin")
    metadata = dict(model=MODEL, revision=REVISION, sequences=len(phrases), length=length, trainable=trainable)
    (output / "benchmark.json").write_text(json.dumps(metadata, indent=2), encoding="utf-8")
    print(json.dumps(metadata))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--length", type=int, default=64, choices=[16, 32, 64, 128, 256, 512])
    parser.add_argument("--download", action="store_true")
    parser.add_argument("--validation-only", action="store_true")
    arguments = parser.parse_args()
    verify_source(arguments.source, arguments.download)
    if not arguments.validation_only:
        export(arguments.source, arguments.output, arguments.length)
    validation(arguments.source, arguments.output, arguments.length)
