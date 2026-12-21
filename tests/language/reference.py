"""Independent, local-only Transformers oracle. Run in an isolated Python environment."""
from argparse import ArgumentParser
import json
from time import perf_counter
import torch
from transformers import AutoModelForCausalLM, AutoTokenizer


def main():
    parser = ArgumentParser()
    parser.add_argument("model")
    parser.add_argument("--tokens", type=int, default=5)
    parser.add_argument("--prompt", action="append")
    parser.add_argument("--threads", type=int, default=2)
    parser.add_argument("--dtype", choices=("float32", "bfloat16"), default="float32")
    parser.add_argument("--attention", choices=("eager", "sdpa"), default="eager")
    args = parser.parse_args()
    torch.set_num_threads(args.threads)
    tokenizer = AutoTokenizer.from_pretrained(args.model, local_files_only=True, trust_remote_code=False)
    model = AutoModelForCausalLM.from_pretrained(
        args.model, local_files_only=True, use_safetensors=True,
        trust_remote_code=False, dtype=getattr(torch, args.dtype), attn_implementation=args.attention,
    ).eval()
    prompts = args.prompt or ["The capital of France is", "Water freezes at zero degrees",
                              "When I look up at night, I see the", "Le ciel est"]
    with torch.inference_mode():
        for text in prompts:
            encoded = tokenizer(text, return_tensors="pt").input_ids
            current = encoded
            outputs, elapsed = [], []
            cache = None
            for _ in range(args.tokens):
                start = perf_counter()
                state = model(input_ids=current, past_key_values=cache, use_cache=True)
                scores = state.logits[0, -1].float()
                cache = state.past_key_values
                best = scores.argmax().item()
                elapsed.append(round((perf_counter() - start) * 1000, 3))
                outputs.append((best, round(scores[best].item(), 6)))
                current = torch.tensor([[best]])
                if best == model.config.eos_token_id:
                    break
            print(json.dumps(dict(prompt=text, input_ids=encoded[0].tolist(), outputs=outputs,
                                  text=tokenizer.decode([i for i, _ in outputs]), ms=elapsed)), flush=True)


if __name__ == "__main__":
    main()
