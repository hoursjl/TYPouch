"""Local-only CTranslate2/OPUS-MT inference and model conversion worker."""
import json
import os
import pathlib
import sys

os.environ.setdefault("OMP_NUM_THREADS", "2")
sys.stdin.reconfigure(encoding="utf-8")
sys.stdout.reconfigure(encoding="utf-8")
sys.stderr.reconfigure(encoding="utf-8")


def deny_network(event, arguments):
    if event.startswith("socket."):
        raise PermissionError("Network access is disabled in the local translation worker")


# The inference/conversion worker is incapable of using Python network clients.
sys.addaudithook(deny_network)


def convert(source, output):
    import ctranslate2
    import shutil
    source, output = pathlib.Path(source), pathlib.Path(output)
    weights = sorted(source.rglob("*.npz"))
    if not weights:
        raise ValueError("No Marian weights in model archive")
    weights = next((p for p in weights if "best" in p.name), weights[0])
    vocabs = sorted(source.rglob("*.yml"))
    vocabs = [p for p in vocabs if ".spm" in p.name or "vocab" in p.name]
    if not vocabs:
        raise ValueError("No Marian vocabulary in model archive")
    # These OPUS-MT packs use a shared bilingual SentencePiece vocabulary.
    ctranslate2.converters.MarianConverter(str(weights), [str(vocabs[0])]).convert(
        str(output), quantization="int8", force=True
    )
    tokenizers = sorted(source.rglob("*.spm"))
    source_sp = next((p for p in tokenizers if "source" in p.name), tokenizers[0])
    target_sp = next((p for p in tokenizers if "target" in p.name), source_sp)
    shutil.copyfile(source_sp, output / "source.spm")
    shutil.copyfile(target_sp, output / "target.spm")
    print(json.dumps({"ok": True}), flush=True)


def translate(directory):
    import ctranslate2
    import sentencepiece as spm
    directory = pathlib.Path(directory)
    metadata = json.loads((directory / "model.json").read_text(encoding="utf-8-sig"))
    request = json.loads(sys.stdin.readline())
    text = request["text"]
    source_sp = spm.SentencePieceProcessor(model_file=str(directory / metadata["sourceTokenizer"]))
    target_sp = spm.SentencePieceProcessor(model_file=str(directory / metadata["targetTokenizer"]))
    translator = ctranslate2.Translator(str(directory / "model"), device="cpu", compute_type="int8", inter_threads=1, intra_threads=2)
    # Bound each sequence without silently dropping long input.
    sequences = []
    for paragraph in text.splitlines():
        tokens = source_sp.encode(paragraph, out_type=str)
        for offset in range(0, len(tokens), 180):
            chunk = tokens[offset:offset + 180]
            prefix = metadata.get("targetPrefix")
            if prefix:
                chunk.insert(0, prefix)
            # Marian conversion sets add_source_eos; CTranslate2 appends it exactly once.
            sequences.append(chunk)
    if not sequences:
        print(json.dumps({"text": ""}))
        return
    results = translator.translate_batch(
        sequences, beam_size=4, max_decoding_length=384, max_batch_size=8,
        no_repeat_ngram_size=3, repetition_penalty=1.1,
    )
    output = []
    for result in results:
        tokens = [token for token in result.hypotheses[0] if token not in ("</s>", "<pad>") and not token.startswith(">>")]
        output.append(target_sp.decode(tokens))
    separator = "" if metadata["pair"] == "en->zh" else " "
    print(json.dumps({"text": separator.join(output)}, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    try:
        if sys.argv[1] == "--convert":
            convert(sys.argv[2], sys.argv[3])
        else:
            translate(sys.argv[1])
    except Exception as error:
        # Keep source text and paths out of process diagnostics.
        print(json.dumps({"error": type(error).__name__}), file=sys.stderr)
        sys.exit(1)
