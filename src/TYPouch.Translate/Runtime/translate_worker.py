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


def prepare_cpp_runtime():
    if os.name != "nt":
        return None
    import ctypes
    import hashlib
    import tempfile

    runtime = pathlib.Path(sys.executable).resolve().parent
    source = runtime / "numpy.libs/msvcp140-263139962577ecda4cd9469ca360a746.dll"
    if not source.is_file():
        return None
    digest = "a4c2229bdc2a2a630acdc095b4d86008e5c3e3bc7773174354f3da4f5beb9cde"
    data = source.read_bytes()
    if hashlib.sha256(data).hexdigest() != digest:
        raise ImportError("Private C++ runtime checksum mismatch")
    def valid(target):
        return target.is_file() and hashlib.sha256(target.read_bytes()).hexdigest() == digest

    def publish(cache):
        target = cache / "msvcp140.dll"
        if not valid(target):
            cache.mkdir(parents=True, exist_ok=True)
            temporary = None
            try:
                with tempfile.NamedTemporaryFile(dir=cache, prefix=".pending-", delete=False) as pending:
                    temporary = pathlib.Path(pending.name)
                    pending.write(data)
                try:
                    os.replace(temporary, target)
                except PermissionError:
                    # A concurrent worker may have published and loaded the same DLL.
                    if not valid(target):
                        raise
            finally:
                if temporary is not None:
                    temporary.unlink(missing_ok=True)
        if not valid(target):
            raise ImportError("Private C++ runtime checksum mismatch")
        return target

    # Read-only deployments use a private user cache, never an unchecked system DLL.
    try:
        target = publish(runtime.parent / ".native-runtime" / digest)
    except OSError:
        local = pathlib.Path(os.environ.get("LOCALAPPDATA", ""))
        if not local.is_absolute():
            local = pathlib.Path(tempfile.gettempdir())
        target = publish(local / "TYPouch" / "native-runtime" / digest)
    # Load before CTranslate2/SentencePiece so a legacy system MSVCP is not selected.
    return ctypes.WinDLL(str(target))


def convert(source, output):
    cpp_runtime = prepare_cpp_runtime()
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


def translate(directory, server=False):
    cpp_runtime = prepare_cpp_runtime()
    import ctranslate2
    import sentencepiece as spm
    # Native tokenizer/model readers on Windows cannot open every Unicode absolute path.
    os.chdir(pathlib.Path(directory).resolve())
    directory = pathlib.Path(".")
    metadata = json.loads((directory / "model.json").read_text(encoding="utf-8-sig"))
    source_sp = spm.SentencePieceProcessor(model_file=str(directory / metadata["sourceTokenizer"]))
    target_sp = spm.SentencePieceProcessor(model_file=str(directory / metadata["targetTokenizer"]))
    translator = ctranslate2.Translator(str(directory / "model"), device="cpu", compute_type="int8", inter_threads=1, intra_threads=2)
    if server:
        print(json.dumps({"ready": True}), flush=True)
    for line in sys.stdin:
        request = json.loads(line)
        text = request["text"]
        if not isinstance(text, str) or len(text) > 12000:
            raise ValueError("Invalid translation request")
        # Reuse tokenizers and model weights; bound each sequence without truncation.
        sequences = []
        for paragraph in text.splitlines():
            tokens = source_sp.encode(paragraph, out_type=str)
            for offset in range(0, len(tokens), 180):
                chunk = tokens[offset:offset + 180]
                prefix = metadata.get("targetPrefix")
                if prefix:
                    chunk.insert(0, prefix)
                # Marian conversion appends source EOS exactly once.
                sequences.append(chunk)
        output = []
        if sequences:
            results = translator.translate_batch(
                sequences, beam_size=4, max_decoding_length=384, max_batch_size=8,
                no_repeat_ngram_size=3, repetition_penalty=1.1,
            )
            for result in results:
                tokens = [token for token in result.hypotheses[0] if token not in ("</s>", "<pad>") and not token.startswith(">>")]
                output.append(target_sp.decode(tokens))
        separator = "" if metadata["pair"] == "en->zh" else " "
        print(json.dumps({"text": separator.join(output)}, ensure_ascii=False), flush=True)
        if not server:
            break


if __name__ == "__main__":
    try:
        if sys.argv[1] == "--convert":
            convert(sys.argv[2], sys.argv[3])
        elif sys.argv[1] == "--server":
            translate(sys.argv[2], server=True)
        else:
            translate(sys.argv[1])
    except Exception as error:
        # Keep source text and paths out of process diagnostics.
        print(json.dumps({"error": type(error).__name__}), file=sys.stderr)
        sys.exit(1)
