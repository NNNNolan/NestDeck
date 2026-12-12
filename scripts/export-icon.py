"""Extract the largest embedded PNG from the application ICO without re-encoding."""

import pathlib
import struct
import sys


def export_icon(source: pathlib.Path, destination: pathlib.Path) -> None:
    data = source.read_bytes()
    reserved, kind, count = struct.unpack_from("<HHH", data)
    if reserved != 0 or kind != 1 or len(data) < 6 + count * 16:
        raise ValueError("Invalid ICO header")
    images = []
    for index in range(count):
        width, height, _, _, _, _, size, offset = struct.unpack_from(
            "<BBBBHHII", data, 6 + index * 16
        )
        if offset + size > len(data):
            raise ValueError("Truncated ICO image")
        image = data[offset : offset + size]
        if image.startswith(b"\x89PNG\r\n\x1a\n"):
            images.append(((width or 256) * (height or 256), image))
    if not images:
        raise ValueError("ICO contains no PNG images")
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_bytes(max(images, key=lambda item: item[0])[1])


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: export-icon.py input.ico output.png")
    export_icon(pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2]))
