from __future__ import annotations

import base64

# Convert.FromBase64String skips these four whitespace characters and refuses any other.
_SKIPPED = str.maketrans("", "", " \t\r\n")


def decode(text: str) -> bytes:
    """Decode base64 text, raising ValueError for anything .NET refuses."""
    symbols = text.translate(_SKIPPED)
    # validate=True refuses symbols outside the alphabet and missing, excess or early padding.
    decoded = base64.b64decode(symbols, validate=True)
    if base64.b64encode(decoded).decode("ascii") != symbols:
        raise ValueError("the last symbol carries bits past the last byte")
    return decoded
