"""Writes the logo as SVG: python docs/resources/logo.py. The numbers are measured in light_logo.png, which has 1024 x 1024 pixels."""
from pathlib import Path

OUTER, INNER = 'A177.2 172.4 0 0', 'A144.6 140.6 0 0'
LINE = [f'M673.5 502{OUTER} 0 402.5 360L353.5 312 330.5 334.5 400.5 400{INNER} 1 495.4 364.5{INNER} 1 640 505{INNER} 1 640 527z',
        f'M312.5 351 289.5 374 339.5 426{OUTER} 0 587 654L565.5 631{INNER} 1 495.4 645.7{INNER} 1 350.8 505{INNER} 1 381.5 419.5z',
        f'M632 616 663 645H763V677H649L608 638.5{OUTER} 0 632 616z']
HAND = [f'M558 521 594.5 556.5 576 574 556 555 522.5 588 565.5 631{INNER} 1 537 640.5L487 590z', f'M673.5 502{OUTER} 1 672.8 526.5H640z']
TICK, SHADE = 'M640 526.5H672.8L632 562 570.5 615 541.5 587 556.5 573 572.5 587.5z', f'M672.8 526.5{OUTER} 1 587 654L565.5 631{INNER} 0 632 562z'


def mark(line, hand, tick):
    # The thin outline in the same color closes the hairlines between two shapes.
    def shape(d, color):
        return f'<path fill="{color}" stroke="{color}" d="{d}"/>'
    return ('<defs><linearGradient id="shade" gradientUnits="userSpaceOnUse" x1="650" y1="540" x2="580" y2="645"><stop stop-color="#e2992b"/><stop offset="1" stop-color="' + tick + '"/></linearGradient></defs>'
            + shape(''.join(LINE), line) + shape(''.join(HAND), hand) + shape(SHADE, 'url(#shade)') + shape(TICK, tick))


here = Path(__file__).parent
LIGHT, DARK = mark('#050746', '#0ab4a6', '#f9a927'), mark('#e3ecfb', '#19b6a8', '#f5a52b')
for name, content in (('logo-light', LIGHT), ('logo-dark', DARK)):
    (here / f'{name}.svg').write_text(f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="280 300 492 390">{content}</svg>\n', newline='\n')
# The icon of the dashboard, the app and the browser tab stands on a tile, because it must be visible on light and dark.
(here / '../../src/Quibbon/wwwroot/icon.svg').write_text(
    f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="14" fill="#1e1f2b"/><g transform="translate(-28.5 -26.9) scale(.115)">{DARK}</g></svg>\n', newline='\n')
