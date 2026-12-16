from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

from ..binary import AssetFormatError
from . import gif, jpeg, png, webp
from .animated_image import AnimatedImage, AnimationFrame, FrameDelay, ImageFileFormat
from .pixel_image import PixelImage, UnsupportedImageError

OTHER_FORMATS = (
    ("BMP", b"BM"),
    ("TIFF", bytes([0x49, 0x49, 0x2A, 0x00])),
    ("TIFF", bytes([0x4D, 0x4D, 0x00, 0x2A])),
    ("DDS", b"DDS "),
    ("KTX 2", bytes([0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB])),
    ("OpenEXR", bytes([0x76, 0x2F, 0x31, 0x01])),
)


@dataclass(frozen=True)
class DecodedImageFile:
    """The first or only picture of a file, with the format's own metadata and the animation if it has one."""

    pixels: PixelImage
    format: ImageFileFormat
    png: png.PngInfo | None = None
    jpeg: jpeg.JpegInfo | None = None
    gif: gif.GifInfo | None = None
    webp: webp.WebPInfo | None = None
    animation: AnimatedImage | None = None


@dataclass(frozen=True)
class DecodedFrames:
    """Every frame of a file, a still being one frame of zero delay."""

    format: ImageFileFormat
    frames: list[AnimationFrame]
    animated: bool
    loop_count: int


def read_file(path: str | Path) -> DecodedImageFile:
    return read(Path(path).read_bytes())


def read(file: bytes) -> DecodedImageFile:
    """Sniffs the bytes, not the name: a PNG keeps its tRNS colour as metadata, never applied."""
    file = bytes(file)
    if png.is_png(file):
        if png.is_animated(file):
            apng = png.read_animated(file)
            return DecodedImageFile(apng.animation.frames[0].canvas, ImageFileFormat.PNG, png=apng.info, animation=apng.animation)
        still = png.read(file)
        return DecodedImageFile(still.pixels, ImageFileFormat.PNG, png=still.info)
    if jpeg.is_jpeg(file):
        decoded = jpeg.read(file)
        return DecodedImageFile(decoded.pixels, ImageFileFormat.JPEG, jpeg=decoded.info)
    if gif.is_gif(file):
        decoded_gif = gif.read(file)
        animation = decoded_gif.animation if len(decoded_gif.animation.frames) > 1 else None
        return DecodedImageFile(decoded_gif.animation.frames[0].canvas, ImageFileFormat.GIF, gif=decoded_gif.info, animation=animation)
    if webp.is_webp(file):
        decoded_webp = webp.read(file)
        if decoded_webp.animation is not None:
            return DecodedImageFile(decoded_webp.animation.frames[0].canvas, ImageFileFormat.WEBP, webp=decoded_webp.info, animation=decoded_webp.animation)
        return DecodedImageFile(decoded_webp.still, ImageFileFormat.WEBP, webp=decoded_webp.info)
    raise UnsupportedImageError(f"The file is {identify(file)}; this library decodes PNG, JPEG, GIF and WebP.")


def decode_frames(file: bytes) -> DecodedFrames:
    """PNG is animated with acTL, GIF with more than one frame, WebP with ANMF frames."""
    file = bytes(file)
    if png.is_png(file) and png.is_animated(file):
        animation = png.read_animated(file).animation
        return DecodedFrames(ImageFileFormat.PNG, list(animation.frames), True, animation.loop_count)
    if png.is_png(file):
        return _still(ImageFileFormat.PNG, png.read(file).pixels)
    if jpeg.is_jpeg(file):
        return _still(ImageFileFormat.JPEG, jpeg.read(file).pixels)
    if gif.is_gif(file):
        animation = gif.read(file).animation
        return DecodedFrames(ImageFileFormat.GIF, list(animation.frames), len(animation.frames) > 1, animation.loop_count)
    if webp.is_webp(file):
        decoded = webp.read(file)
        if decoded.animation is not None:
            return DecodedFrames(ImageFileFormat.WEBP, list(decoded.animation.frames), True, decoded.animation.loop_count)
        return _still(ImageFileFormat.WEBP, decoded.still)
    raise AssetFormatError("The file is not a PNG, JPEG, GIF or WebP image.")


def _still(image_format: ImageFileFormat, pixels: PixelImage) -> DecodedFrames:
    return DecodedFrames(image_format, [AnimationFrame(pixels, FrameDelay.zero())], False, 0)


def identify(file: bytes) -> str:
    for name, signature in OTHER_FORMATS:
        if file.startswith(signature):
            return name
    return "not a recognised image"


__all__ = ["DecodedFrames", "DecodedImageFile", "ImageFileFormat", "decode_frames", "identify", "read", "read_file"]
