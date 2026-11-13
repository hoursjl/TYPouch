import argparse
import json
import logging
import math
import os
from pathlib import Path
import sys
import unicodedata

# One owned CPU-only request; no network clients or model downloads are used.
MAX_PIXELS = 16_000_000
MAX_BYTES = 16 * 1024 * 1024


def _cjk(char):
    value = ord(char)
    return (0x3400 <= value <= 0x9fff or 0xf900 <= value <= 0xfaff
            or 0x20000 <= value <= 0x323af)


def _narrow_punctuation(text, width, height):
    return len(text) == 1 and unicodedata.category(text).startswith('P') and width < height * .6


def _needs_space(left, right, gap, height, left_width, right_width):
    a, b = left[-1], right[0]
    if a.isspace() or b.isspace() or not math.isfinite(gap):
        return False
    before, after = unicodedata.category(a), unicodedata.category(b)
    # Slash separators keep measured spaces, including fullwidth Latin/CJK labels.
    if a in '/\\／＼' or b in '/\\／＼':
        threshold = .30 if _cjk(a) or _cjk(b) else .20
    elif any(_narrow_punctuation(text, width, height)
             and (0x3000 <= ord(text) <= 0x303f or 0xff01 <= ord(text) <= 0xff65)
             for text, width in ((left, left_width), (right, right_width))):
        # A narrow punctuation glyph leaves space inside its full character cell.
        threshold = 1.1
    elif (before == 'Pi' and _cjk(b) and _narrow_punctuation(left, left_width, height)
          or after == 'Pf' and _cjk(a) and _narrow_punctuation(right, right_width, height)):
        threshold = 1
    else:
        threshold = .30 if _cjk(a) and _cjk(b) else .20
    return gap > height * threshold


def arrange(items):
    rows = []
    for box, text, _ in sorted(items or [], key=lambda x: (min(p[1] for p in x[0]), min(p[0] for p in x[0]))):
        left, right = min(p[0] for p in box), max(p[0] for p in box)
        top, bottom = min(p[1] for p in box), max(p[1] for p in box)
        height = max(1, bottom - top)
        token = (left, right, top, bottom, text)
        row = next((r for r in reversed(rows) if abs(r['center'] - (top + bottom) / 2) <= min(r['height'], height) * .45), None)
        if row is None:
            rows.append({'center': (top + bottom) / 2, 'height': height, 'tokens': [token]})
        else:
            row['tokens'].append(token)
    output = []
    for row in rows:
        parts = []
        previous = None
        for token in sorted(row['tokens']):
            text = token[4]
            if not text:
                continue
            if previous is not None:
                gap = token[0] - previous[1]
                if _needs_space(previous[4], text, gap, row['height'], previous[1] - previous[0], token[1] - token[0]):
                    parts.append(' ')
            parts.append(text)
            previous = token
        if parts:
            output.append(''.join(parts))
    return '\n'.join(output)


def _recover_spaces(image, item):
    import numpy as np
    box, text = item[:2]
    if len(item) < 5:
        return text
    boxes, chars = item[3:5]
    # Character boxes are CTC estimates, not measured glyph boundaries.
    if len(boxes) != len(chars) or ''.join(chars) != text or any(len(c) != 1 for c in chars):
        return text
    x0 = max(0, int(min(p[0] for p in box)))
    x1 = min(image.width, int(math.ceil(max(p[0] for p in box))))
    y0 = max(0, int(min(p[1] for p in box)))
    y1 = min(image.height, int(math.ceil(max(p[1] for p in box))))
    height = y1 - y0
    # Bound projection cost and avoid tilted or vertical text.
    if not 6 <= height <= 256 or x1 <= x0 or abs(box[0][1] - box[1][1]) >= (x1 - x0) * .02:
        return text
    crop = np.asarray(image.crop((x0, y0, x1, y1))).astype('float32')
    border = np.concatenate((crop[:2].reshape(-1, 3), crop[-2:].reshape(-1, 3)))
    background = np.median(border, axis=0)
    if np.quantile(np.max(abs(border - background), axis=1), .8) > 16:
        return text
    occupied = np.sum(np.max(abs(crop - background), axis=2) > 40, axis=0) >= max(1, height * .06)
    centers = [(min(p[0] for p in b) + max(p[0] for p in b)) / 2 - x0 for b in boxes]
    if not all(math.isfinite(c) for c in centers) or any(a >= b for a, b in zip(centers, centers[1:])):
        return text
    output = []
    for index, char in enumerate(chars):
        if index:
            previous = chars[index - 1]
            gap = min(p[0] for p in boxes[index]) - max(p[0] for p in boxes[index - 1])
            eligible = (previous.isalnum() and char.isalnum()
                        and not (_cjk(previous) and _cjk(char)) and gap > height * .2)
            if eligible:
                center = round((centers[index - 1] + centers[index]) / 2)
                low = max(0, math.ceil(centers[index - 1]))
                high = min(len(occupied), math.floor(centers[index]) + 1)
                runs, start = [], None
                for x in range(low, high + 1):
                    if x < high and not occupied[x]:
                        if start is None:
                            start = x
                    elif start is not None:
                        runs.append((start, x))
                        start = None
                run = min(runs, key=lambda r: abs((r[0] + r[1]) / 2 - center)) if runs else (center, center)
                # Thin letters also leave blank pixels; require both independent gaps.
                if run[0] > low and run[1] < high and run[1] - run[0] > height * .24:
                    output.append(' ')
        output.append(char)
    return ''.join(output)


def _recognize_lines(engine, image):
    classifier = getattr(engine, 'text_cls', None)
    if classifier is None:
        items, _ = engine(image)
        return items
    directions = []
    reliable = True

    def classify(images):
        nonlocal reliable
        result = classifier(images)
        try:
            labels = result[1]
            if not labels:
                reliable = False
            for label in labels:
                if len(label) != 2 or not math.isfinite(float(label[1])):
                    reliable = False
                directions.append(str(label[0]))
        except (IndexError, TypeError, ValueError, OverflowError):
            reliable = False
        return result

    try:
        # This engine is owned by one request; always restore its classifier.
        engine.text_cls = classify
        try:
            items, _ = engine(image, return_word_box=True)
        finally:
            engine.text_cls = classifier
    except (IndexError, ValueError, TypeError):
        # Unavailable character geometry must not prevent ordinary recognition.
        items, _ = engine(image)
        return items
    # RapidOCR 1.4.4 does not rotate character boxes after its 180-degree classifier.
    if not reliable or not directions or any(label != '0' for label in directions):
        return [item[:3] for item in items or []]
    return [(item[0], _recover_spaces(image, item), item[2]) for item in items or []]


def _axis_cuts(image, axis, protected=()):
    import numpy as np
    length = image.height if axis else image.width
    if length <= 2000:
        return [0, length]
    # Quiet pixels alone can sit between disconnected strokes of one glyph.
    quiet = np.ptp(np.asarray(image), axis=1 if axis else 0).max(axis=1) <= 8
    for low, high in protected:
        quiet[max(0, int(math.floor(low)) - 8):min(length, int(math.ceil(high)) + 8)] = False
    cuts = [0]
    while length - cuts[-1] > 1900:
        start, stop = cuts[-1] + 1000, cuts[-1] + 1800
        band = quiet[start:stop]
        runs = np.flatnonzero(np.convolve(band.astype('uint8'), np.ones(32, dtype='uint8'), mode='valid') == 32)
        candidates = runs
        if not len(candidates):
            # An uncertain seam must not cut through text, tables or pictures.
            return [0, length]
        cuts.append(start + int(candidates[-1]) + 16)
    return cuts + [length]


def _image_regions(image, boxes=()):
    if max(image.size) <= 2000:
        return [(0, 0, image.width, image.height)]
    axis = 1 if image.height >= image.width else 0
    protected = [[(min(p[d] for p in box), max(p[d] for p in box)) for box in boxes] for d in (0, 1)]
    cuts = _axis_cuts(image, axis, protected[axis])
    regions = []
    for a, b in zip(cuts, cuts[1:]):
        bounds = (0, a, image.width, b) if axis else (a, 0, b, image.height)
        part = image.crop(bounds)
        other = _axis_cuts(part, 1 - axis, protected[1 - axis])
        for c, d in zip(other, other[1:]):
            regions.append((c, a, d, b) if axis else (a, c, b, d))
    # The original image is still handled by the bounded detector on fallback.
    return regions if len(regions) <= 32 else [(0, 0, image.width, image.height)]


def _recognize_image(engine, image):
    from PIL import ImageOps
    # Preserve detected text runs before considering any split of a large image.
    boxes = []
    if max(image.size) > 2000:
        boxes, _ = engine(image, use_cls=False, use_rec=False)
    regions = _image_regions(image, boxes or [])
    if len(regions) == 1:
        return _recognize_lines(engine, image)
    result = []
    for left, top, right, bottom in regions:
        part = image.crop((left, top, right, bottom))
        part = ImageOps.expand(part, border=16, fill=part.getpixel((0, 0)))
        items = _recognize_lines(engine, part)
        for box, text, score in items or []:
            # Restore every piece to the original image before arranging rows.
            result.append(([[x - 16 + left, y - 16 + top] for x, y in box], text, score))
    return result


def recognize(root, request):
    from PIL import Image, ImageOps
    path = Path(request.get('imagePath', ''))
    if request.get('op') != 'recognize' or not path.is_absolute() or path != root / 'capture.png':
        raise ValueError('request')
    if path.is_symlink() or not path.is_file() or path.stat().st_size > MAX_BYTES:
        raise ValueError('request')
    with Image.open(path) as source:
        if source.format != 'PNG' or max(source.size) > 10000 or source.width * source.height > MAX_PIXELS:
            return {'ok': False, 'error': {'kind': 'image_limit'}}
        image = source.convert('RGB')
    # Scale only small captures; large screenshots retain their original text size.
    if image.height < 64 and image.width <= 2048:
        image = image.resize((image.width * 2, image.height * 2), Image.Resampling.BICUBIC)
        image = ImageOps.expand(image, border=16, fill=image.getpixel((0, 0)))
    logging.disable(logging.CRITICAL)
    from rapidocr_onnxruntime import RapidOCR
    engine = RapidOCR(intra_op_num_threads=2, inter_op_num_threads=1,
                      det_limit_type='max', det_limit_side_len=960, max_side_len=10000)
    # Keep original pixels for recognition; detection retains its own size limit.
    result = _recognize_image(engine, image)
    return {'ok': True, 'text': arrange(result), 'language': 'zh-Hans+en / RapidOCR'}


def main():
    sys.stdin.reconfigure(encoding='utf-8-sig')
    sys.stdout.reconfigure(encoding='utf-8')
    parser = argparse.ArgumentParser()
    parser.add_argument('--ImageRoot', required=True)
    args = parser.parse_args()
    root = Path(args.ImageRoot)
    try:
        if not root.is_absolute() or root.is_symlink() or not root.is_dir():
            raise ValueError('request')
        line = sys.stdin.readline(8193)
        if not line or len(line) > 8192 or sys.stdin.read(1):
            raise ValueError('request')
        response = recognize(root, json.loads(line))
    except (ValueError, OSError, json.JSONDecodeError):
        response = {'ok': False, 'error': {'kind': 'request'}}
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
