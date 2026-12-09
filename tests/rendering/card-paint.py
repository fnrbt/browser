"""Run via tools/heavy.sh -t 30 -m 4 python3 tests/rendering/card-paint.py.

One card strip; check the rendered pixels, not a second implementation of layout.
"""
import base64
import os
from pathlib import Path
import subprocess
import tempfile


def rgb_crop(path, width, height):
    return subprocess.check_output(['ffmpeg', '-v', 'error', '-i', str(path),
                                    '-vf', f'crop={width}:{height}:0:0', '-frames:v', '1',
                                    '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-'])


HERE = Path(__file__).resolve().parent
APP = HERE.parents[1] / 'app/bin/Debug/net10.0/App.dll'


def main():
    source = HERE / 'picture-srcset/red-1x.png'
    data = base64.b64encode(source.read_bytes()).decode('ascii')
    photo = tuple(rgb_crop(source, 1, 1))
    with tempfile.TemporaryDirectory() as scratch:
        out = Path(scratch)
        page = out / 'cards.html'
        page.write_text(f'''<!doctype html><style>
          body {{ margin:0; background:white }}
          main {{ display:flex; flex-wrap:wrap; width:240px; gap:8px 12px }}
          article {{ flex:0 0 calc(50% - 6px); height:32px; background:navy }}
          .photo {{ position:relative; border:2px solid black; padding:4px; box-sizing:border-box }}
          img {{ position:absolute; top:0; left:0; width:100%; height:100% }}
        </style><main><article class="photo"><img src="data:image/png;base64,{data}"></article><article></article><article></article></main>''')
        subprocess.run(['dotnet', str(APP), '--browse', page.as_uri(), '--wait', '300', '--out', str(out)],
                       env={**os.environ, 'BROWSE_HEIGHT': '100'}, check=True)
        pixels = rgb_crop(out / 'browse-initial.png', 240, 64)
        for region, point, expected in [
            ('frame left of decoded photo', (1, 15), (0, 0, 0)),
            ('photo fills the padding box', (111, 15), photo),
            ('gutter between first-row cards', (120, 15), (255, 255, 255)),
            ('second card beside photo', (130, 15), (0, 0, 128)),
            ('third card on next row', (10, 42), (0, 0, 128)),
        ]:
            x, y = point
            offset = (y * 240 + x) * 3
            actual = tuple(pixels[offset:offset + 3])
            if actual != expected:
                raise SystemExit(f'{region} at {point}: expected {expected}, painted {actual}')
    print('PASS: decoded card image, frame, gutter and wrapped row')


if __name__ == '__main__':
    main()
