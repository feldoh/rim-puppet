# /// script
# requires-python = ">=3.9"
# dependencies = [
#   "Pillow>=11.0.0",
# ]
# ///
"""
imgutil.py — Screenshot utility CLI for RimWorld test automation.

Usage: uv run imgutil.py <command> [args]

Commands:
  crop  <input> <x0> <y0> <x1> <y1> [output]   Crop image, print output path
  zoom  <input> <x0> <y0> <x1> <y1> [output]   Crop + 2x upscale for readability
  size  <input>                                  Print "width height"
"""

import argparse
import os
import sys
import tempfile
import time

from PIL import Image


def _auto_out(prefix):
    return os.path.join(tempfile.gettempdir(), f"rw_{prefix}_{int(time.time() * 1000)}.png")


def cmd_crop(args):
    img = Image.open(args.input)
    crop = img.crop((args.x0, args.y0, args.x1, args.y1))
    out = args.output or _auto_out("crop")
    crop.save(out)
    print(out)


def cmd_zoom(args):
    img = Image.open(args.input)
    crop = img.crop((args.x0, args.y0, args.x1, args.y1))
    w, h = crop.size
    zoomed = crop.resize((w * 2, h * 2), Image.NEAREST)
    out = args.output or _auto_out("zoom")
    zoomed.save(out)
    print(out)


def cmd_size(args):
    img = Image.open(args.input)
    print(f"{img.width} {img.height}")


def main():
    parser = argparse.ArgumentParser(prog="imgutil", description="Image utility CLI")
    sub = parser.add_subparsers(dest="command", required=True)

    for name in ("crop", "zoom"):
        p = sub.add_parser(name)
        p.add_argument("input")
        p.add_argument("x0", type=int)
        p.add_argument("y0", type=int)
        p.add_argument("x1", type=int)
        p.add_argument("y1", type=int)
        p.add_argument("output", nargs="?", default=None)

    p_size = sub.add_parser("size")
    p_size.add_argument("input")

    args = parser.parse_args()
    {"crop": cmd_crop, "zoom": cmd_zoom, "size": cmd_size}[args.command](args)


if __name__ == "__main__":
    main()
