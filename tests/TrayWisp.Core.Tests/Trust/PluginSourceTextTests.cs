using System.Globalization;
using System.Text;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;
using Xunit;

namespace TrayWisp.Core.Tests.Trust;

// Preparing plugin source for review: strict decoding, encodings the interpreters agree about, visible marks, bounds.
public sealed class PluginSourceTextTests
{
    private static PluginSourceText Utf8(string text, PluginLanguage language = PluginLanguage.JavaScript) => PluginSourceText.Create(Encoding.UTF8.GetBytes(text), language);

    private static string Mark(int codePoint) => PluginSourceText.MarkStart + "U+" + codePoint.ToString("X4", CultureInfo.InvariantCulture) + PluginSourceText.MarkEnd;

    [Theory]
    [InlineData("")]
    [InlineData("Write-Output 'x'\n")]
    [InlineData("a\tb  c   \n\n\n  indented\n\ttabbed")]
    [InlineData("C:\\users\\u202E \\u0041 %PATH% ${x} `n")]
    [InlineData("<Button Click=\"x\"/> & _underscore {Binding}")]
    public void OrdinaryTextIsShownUnchanged(string text)
    {
        PluginSourceText source = Utf8(text);
        Assert.True(source.IsDisplayable);
        Assert.Equal(text, source.DisplayText);
        Assert.Equal(0, source.MarkedCharacters);
        Assert.Equal(text.Count(c => c == '\n') + 1, source.LineCount);
        Assert.Equal(text.Split('\n').Max(line => line.Length), source.LongestLine);
    }

    [Fact]
    public void LettersOfEveryScriptCombiningMarksAndEmojiAreKept()
    {
        string text = "caf\u00E9 \u03B1\u03B2\u03B3 \u4E2D\u6587 e\u0301 " + char.ConvertFromUtf32(0x1F680) + " \u20AC\u2018\u2019";
        PluginSourceText source = Utf8(text);
        Assert.Equal(text, source.DisplayText);
        Assert.False(source.HasRightToLeftText);
    }

    [Theory]
    [InlineData(0x0001)]
    [InlineData(0x0008)]
    [InlineData(0x000B)]
    [InlineData(0x000C)]
    [InlineData(0x001B)]
    [InlineData(0x007F)]
    [InlineData(0x00A0)]
    [InlineData(0x00AD)]
    [InlineData(0x034F)]
    [InlineData(0x0600)]
    [InlineData(0x061C)]
    [InlineData(0x115F)]
    [InlineData(0x180E)]
    [InlineData(0x200B)]
    [InlineData(0x200D)]
    [InlineData(0x200E)]
    [InlineData(0x202A)]
    [InlineData(0x202E)]
    [InlineData(0x2066)]
    [InlineData(0x2069)]
    [InlineData(0x2800)]
    [InlineData(0x3000)]
    [InlineData(0x3164)]
    [InlineData(0xE000)]
    [InlineData(0xFE0F)]
    [InlineData(0xFEFF)]
    [InlineData(0xFFA0)]
    [InlineData(0xFFF9)]
    [InlineData(0xFFFE)]
    [InlineData(0xE0041)]
    [InlineData(0xE0100)]
    [InlineData(0x27E6)]
    public void HiddenReorderingAndAmbiguousCharactersAreMarked(int codePoint)
    {
        string character = char.ConvertFromUtf32(codePoint);
        PluginSourceText source = Utf8("a" + character + "b");
        Assert.Equal("a" + Mark(codePoint) + "b", source.DisplayText);
        Assert.Equal(1, source.MarkedCharacters);
    }

    [Theory]
    [InlineData(0x000D)]
    [InlineData(0x0085)]
    [InlineData(0x2028)]
    [InlineData(0x2029)]
    public void CharactersSomeInterpretersTreatAsLineBreaksAreMarkedAndBreakTheLine(int codePoint)
    {
        // "// comment<U+2028>evil()" is code after the comment in JavaScript.
        PluginSourceText source = Utf8("// comment" + (char)codePoint + "evil()");
        Assert.Equal("// comment" + Mark(codePoint) + "\nevil()", source.DisplayText);
        Assert.Equal(2, source.LineCount);
    }

    [Fact]
    public void LineEndingsAreShownAsOneLineBreakEach()
    {
        Assert.Equal("a\nb\nc\n", Utf8("a\r\nb\nc\r\n").DisplayText);
        Assert.Equal("a" + Mark(0x0D) + "\n\nb", Utf8("a\r\r\nb").DisplayText);
    }

    [Fact]
    public void TextThatImitatesAMarkCannotBeConfusedWithOne()
    {
        string imitation = PluginSourceText.MarkStart + "U+202E" + PluginSourceText.MarkEnd;
        PluginSourceText real = Utf8("x" + (char)0x202E);
        PluginSourceText fake = Utf8("x" + imitation);
        Assert.Equal("x" + imitation, real.DisplayText);
        Assert.NotEqual(real.DisplayText, fake.DisplayText);
        Assert.Equal("x" + Mark(PluginSourceText.MarkStart) + "U+202E" + PluginSourceText.MarkEnd, fake.DisplayText);
    }

    // The display determines the source, up to CR LF: seeded random texts are reconstructed from it.
    [Fact]
    public void TheDisplayIsUnambiguous()
    {
        int[] alphabet = ['a', ' ', '\t', '\n', '\r', '\\', 'u', 'U', '+', '2', '0', 'E', 0x27E6, 0x27E7, 0x202E, 0x200B, 0x2028, 0x85, 0xA0, 0xE9, 0x1F680, 0xE0041];
        var random = new Random(7);
        for (int i = 0; i < 2000; i++)
        {
            string text = string.Concat(Enumerable.Range(0, random.Next(0, 40)).Select(_ => char.ConvertFromUtf32(alphabet[random.Next(alphabet.Length)])));
            PluginSourceText source = Utf8(text);
            Assert.True(source.IsDisplayable);
            Assert.Equal(text.Replace("\r\n", "\n", StringComparison.Ordinal), Decode(source.DisplayText));
            Assert.DoesNotContain(source.DisplayText, c => char.IsControl(c) && c is not ('\t' or '\n'));
        }
    }

    private static string Decode(string display)
    {
        var text = new StringBuilder();
        for (int i = 0; i < display.Length; i++)
        {
            if (display[i] != PluginSourceText.MarkStart)
            {
                text.Append(display[i]);
                continue;
            }

            int end = display.IndexOf(PluginSourceText.MarkEnd, i);
            int value = int.Parse(display.AsSpan(i + 3, end - i - 3), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            text.Append(char.ConvertFromUtf32(value));
            i = value is '\r' or 0x85 or 0x2028 or 0x2029 ? end + 1 : end;
        }

        return text.ToString();
    }

    [Fact]
    public void SupportedEncodingsAreDecodedAndReported()
    {
        const string Text = "Write-Output 'caf\u00E9'\n";
        (byte[] Bytes, PluginSourceEncoding Encoding)[] cases =
        [
            ([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Text)], PluginSourceEncoding.Utf8WithByteOrderMark),
            ([0xFF, 0xFE, .. Encoding.Unicode.GetBytes(Text)], PluginSourceEncoding.Utf16LittleEndian),
            ([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(Text)], PluginSourceEncoding.Utf16BigEndian),
        ];
        foreach ((byte[] bytes, PluginSourceEncoding encoding) in cases)
        {
            PluginSourceText source = PluginSourceText.Create(bytes, PluginLanguage.PowerShell);
            Assert.True(source.IsDisplayable);
            Assert.Equal(encoding, source.Encoding);
            Assert.Equal(Text, source.DisplayText);
        }

        Assert.Equal(PluginSourceEncoding.Utf8, Utf8(Text).Encoding);
    }

    [Fact]
    public void ASecondByteOrderMarkIsMarked() =>
        Assert.Equal(Mark(0xFEFF) + "x", PluginSourceText.Create([0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, (byte)'x'], PluginLanguage.JavaScript).DisplayText);

    [Theory]
    [InlineData(new byte[] { (byte)'a', 0xFF, (byte)'b' })]
    [InlineData(new byte[] { 0xC3 })]
    [InlineData(new byte[] { 0xC0, 0x80 })]
    [InlineData(new byte[] { 0xED, 0xA0, 0x80 })]
    [InlineData(new byte[] { 0xF5, 0x80, 0x80, 0x80 })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x41 })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x00, 0xD8 })]
    [InlineData(new byte[] { 0xFE, 0xFF, 0xDC, 0x00 })]
    public void MalformedTextIsRejectedAndNeverShownWithReplacementCharacters(byte[] bytes)
    {
        PluginSourceText source = PluginSourceText.Create(bytes, PluginLanguage.PowerShell);
        Assert.Equal(PluginSourceProblem.MalformedEncoding, source.Problem);
        Assert.Empty(source.DisplayText);
        Assert.NotEmpty(source.Explanation);
    }

    [Theory]
    [InlineData(new byte[] { (byte)'M', (byte)'Z', 0x90, 0x00 })]
    [InlineData(new byte[] { (byte)'a', 0x00, (byte)'b', 0x00 })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x00, 0x00, 0x41, 0x00, 0x00, 0x00 })]
    [InlineData(new byte[] { 0x00, 0x00, 0xFE, 0xFF })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x41, 0x00, 0x00, 0x00 })]
    public void BinaryAndUtf32DataIsRejected(byte[] bytes)
    {
        PluginSourceText source = PluginSourceText.Create(bytes, PluginLanguage.PowerShell);
        Assert.Contains(source.Problem, new[] { PluginSourceProblem.Binary, PluginSourceProblem.UnsupportedEncoding });
        Assert.Empty(source.DisplayText);
    }

    // U+0113 is C4 93 in UTF-8; in Windows-1252 the byte 93 is a left double quotation mark, which ends a PowerShell string.
    [Theory]
    [InlineData(PluginLanguage.PowerShell)]
    [InlineData(PluginLanguage.Batch)]
    public void NonAsciiScriptsWithoutAByteOrderMarkAreAmbiguousForWindowsPowerShell(PluginLanguage language)
    {
        Assert.Equal(PluginSourceProblem.AmbiguousEncoding, Utf8("$x = \"\u0113; evil; \u0113\"", language).Problem);
        Assert.True(Utf8("$x = \"plain\"", language).IsDisplayable);
        Assert.True(Utf8("$x = \"\u0113\"", PluginLanguage.Python).IsDisplayable);
        Assert.True(Utf8("$x = \"\u0113\"", PluginLanguage.JavaScript).IsDisplayable);
    }

    [Theory]
    [InlineData(PluginLanguage.Python)]
    [InlineData(PluginLanguage.JavaScript)]
    [InlineData(PluginLanguage.Bash)]
    public void Utf16IsRejectedForInterpretersThatDoNotReadIt(PluginLanguage language) =>
        Assert.Equal(PluginSourceProblem.UnsupportedEncoding, PluginSourceText.Create([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("x")], language).Problem);

    [Theory]
    [InlineData("# -*- coding: utf-7 -*-\nprint(1)", false)]
    [InlineData("#!/usr/bin/env python\n# vim: set fileencoding=latin-1 :\n", false)]
    [InlineData("#coding:cp1252", false)]
    [InlineData("\t \f# coding= \tutf_16\n", false)]
    [InlineData("# coding: utf-8 coding: utf-7\n", false)]
    [InlineData("x = 1\r# coding: utf-7\r", false)]
    [InlineData("# x\r\n# coding: utf-7\r\n", false)]
    [InlineData("# -*- coding: utf-8 -*-\n", true)]
    [InlineData("# coding: UTF_8\n", true)]
    [InlineData("# coding=utf8\n", true)]
    [InlineData("# coding: utf-8-unix\n", true)]
    [InlineData("# encoding means something else\n", true)]
    [InlineData("# one\n# two\n# coding: utf-7\n", true)]
    [InlineData("coding = 'latin-1'\n", true)]
    public void APythonFileThatDeclaresAnotherEncodingIsRejected(string text, bool displayable)
    {
        Assert.Equal(displayable, Utf8(text, PluginLanguage.Python).IsDisplayable);
        Assert.True(Utf8(text, PluginLanguage.JavaScript).IsDisplayable);
    }

    [Fact]
    public void RightToLeftLettersAreReported()
    {
        Assert.True(Utf8("x = '\u05D0\u05D1'").HasRightToLeftText);
        Assert.True(Utf8("x = '\u0627'").HasRightToLeftText);
    }

    [Fact]
    public void TextBeyondADisplayLimitIsRejectedAndNeverCutOff()
    {
        Assert.True(Utf8(new string('a', PluginSourceText.MaxLineLength)).IsDisplayable);
        Assert.Equal(PluginSourceProblem.NotDisplayable, Utf8(new string('a', PluginSourceText.MaxLineLength + 1)).Problem);
        Assert.Equal(PluginSourceProblem.NotDisplayable, Utf8(new string('a', PluginSourceText.MaxLineLength + 1) + "\nb").Problem);
        Assert.True(Utf8(new string('\n', PluginSourceText.MaxLines - 1)).IsDisplayable);
        Assert.Equal(PluginSourceProblem.NotDisplayable, Utf8(new string('\n', PluginSourceText.MaxLines)).Problem);

        // Marks count: a short source can grow beyond the limit.
        string marks = string.Concat(Enumerable.Repeat(new string((char)0x1B, 300) + "\n", 1000));
        PluginSourceText source = Utf8(marks);
        Assert.Equal(PluginSourceProblem.NotDisplayable, source.Problem);
        Assert.Empty(source.DisplayText);
    }
}
