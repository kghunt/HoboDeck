"""make_icon.py <HoboDeck.ico> <icon.png>"""
import sys

from PIL import Image

i = Image.open(sys.argv[1])
i.size = max(i.info["sizes"])
i.convert("RGBA").resize((256, 256)).save(sys.argv[2])
