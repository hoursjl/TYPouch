import argparse
import json
import shutil
from pathlib import Path
import sys

# The bridge launches only the bundled wxOCR child and uses local Mojo IPC.
sys.path.insert(0, str(Path(__file__).resolve().parent))
from ocr_rapid_worker import arrange
from ocr_wx_bridge import recognize


def main():
    sys.stdin.reconfigure(encoding='utf-8-sig')
    sys.stdout.reconfigure(encoding='utf-8')
    parser = argparse.ArgumentParser()
    parser.add_argument('--ImageRoot', required=True)
    root = Path(parser.parse_args().ImageRoot)
    try:
        line = sys.stdin.readline(8193)
        if not root.is_absolute() or root.is_symlink() or not root.is_dir() or not line or len(line) > 8192 or sys.stdin.read(1):
            raise ValueError('request')
        request = json.loads(line)
        path = Path(request.get('imagePath', ''))
        if request.get('op') != 'recognize' or not path.is_absolute() or path != root / 'capture.png' or path.is_symlink() or path.stat().st_size > 16 * 1024 * 1024:
            raise ValueError('request')
        from PIL import Image, ImageOps
        with Image.open(path) as source:
            if source.format != 'PNG' or max(source.size) > 10000 or source.width * source.height > 16_000_000:
                print(json.dumps({'ok': False, 'error': {'kind': 'image_limit'}}))
                return 1
            image = source.convert('RGB')
        prepared = path
        if image.height < 64 and image.width <= 2048:
            image = image.resize((image.width * 2, image.height * 2), Image.Resampling.BICUBIC)
            image = ImageOps.expand(image, border=16, fill=image.getpixel((0, 0)))
            prepared = root / 'wx-prepared.png'
            image.save(prepared)
        runtime = Path(sys.executable).resolve().parent / 'wx'
        # The host writes an adjacent debug log; keep it inside this owned request.
        host = root / 'wx-host'
        host.mkdir(exist_ok=True)
        shutil.copy2(runtime / 'host/Weixin.exe', host / 'Weixin.exe')
        result = recognize(prepared, runtime / 'plugin/wxocr.dll', runtime / 'host/runtime', host / 'Weixin.exe', root)
        response = {'ok': True, 'text': arrange(result), 'language': 'zh-Hans+en / wxOCR'}
    except (ValueError, OSError, json.JSONDecodeError):
        response = {'ok': False, 'error': {'kind': 'request'}}
    except RuntimeError as error:
        kind = str(error) if str(error) in ('timeout', 'initialization', 'request') else 'recognition'
        response = {'ok': False, 'error': {'kind': kind}}
    except Exception:
        response = {'ok': False, 'error': {'kind': 'initialization'}}
    encoded = json.dumps(response, ensure_ascii=False)
    if len(encoded.encode('utf-8')) > 2 * 1024 * 1024:
        encoded = json.dumps({'ok': False, 'error': {'kind': 'image_limit'}})
        response['ok'] = False
    print(encoded)
    return 0 if response.get('ok') else 1


if __name__ == '__main__':
    sys.exit(main())
