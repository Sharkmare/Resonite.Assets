using System.Text;

namespace Resonite.Assets.Binary;

internal static class TextEncodings
{
    public static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
}
