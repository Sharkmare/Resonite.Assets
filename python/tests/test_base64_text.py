import pytest

from resonite_assets import base64_text

# The lists of rust/src/base64.rs, measured on .NET 11 Convert.FromBase64String.
ACCEPTED = [("", b""), ("AA==", b"\0"), ("AAA=", b"\0\0"), ("QQ==", b"A"), ("QUJD", b"ABC"), ("QU JD", b"ABC"), (" QUJD ", b"ABC"),
            ("QUJD\n", b"ABC"), ("QU\tJD", b"ABC"), ("QUJD\r\n", b"ABC"), ("Q Q = =", b"A"), ("QUI=", b"AB")]
REFUSED = ["QR==", "QQ", "QQ=", "Q===", "A===", "QQ==QQ==", "QQ=A", "====", "QUJ=", "-_8=", "QUJD\u00a0", "QU\u000bJD", "QU\u000cJD"]


@pytest.mark.parametrize("text, decoded", ACCEPTED)
def test_accepts_what_dotnet_accepts(text, decoded):
    assert base64_text.decode(text) == decoded


@pytest.mark.parametrize("text", REFUSED)
def test_refuses_what_dotnet_refuses(text):
    with pytest.raises(ValueError):
        base64_text.decode(text)


def test_every_byte_round_trips():
    import base64
    every_byte = bytes(range(256))
    assert base64_text.decode(base64.b64encode(every_byte).decode("ascii")) == every_byte
