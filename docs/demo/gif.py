"""Makes one GIF of the numbered pictures in a folder: python gif.py FOLDER OUT.gif  (needs Pillow)"""
import sys
from pathlib import Path
from PIL import Image

files = sorted(Path(sys.argv[1]).glob('[0-9]*.png'))
pictures = [Image.open(f).convert('RGB') for f in files]
# One palette for all, from pictures of the whole story, so that colors do not flicker.
some = pictures[::12]
sheet = Image.new('RGB', (600, 338 * len(some)))
for i, p in enumerate(some):
    sheet.paste(p.resize((600, 338)), (0, 338 * i))
# Small but important colors, such as the red of an alarm, get lost otherwise.
kept = ['ff6f61', '62c983', 'ffc45c', '5fd3b3', '0d2b25', '14382f', 'e8b454', 'eaf5f1', 'e3ecfb', '19b6a8', 'f5a52b']
found = sheet.quantize(120, method=Image.Quantize.MEDIANCUT).getpalette()[:360]
palette = Image.new('P', (1, 1))
palette.putpalette(found + [int(c[i:i + 2], 16) for c in kept for i in (0, 2, 4)])
frames = [p.quantize(palette=palette, dither=Image.Dither.NONE) for p in pictures]
frames[0].save(sys.argv[2], save_all=True, append_images=frames[1:], duration=80, loop=0, optimize=False)
