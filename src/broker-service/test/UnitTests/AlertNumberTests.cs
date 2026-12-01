using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using EasyTrade.BrokerService.Entities.Alerts;
using EasyTrade.BrokerService.Entities.Alerts.DTO;
using EasyTrade.BrokerService.Entities.Alerts.Repository;

namespace EasyTrade.BrokerService.Test.UnitTests
{
    public class AlertNumberTests
    {
        // The defaults MVC binds request bodies with.
        private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);

        private static readonly ExactDecimalJsonConverter Converter = new();

        private static readonly Guid FixedAccountId = new("a0000000-0000-4000-8000-000000000000");
        private static readonly Guid FixedInstrumentId = new(
            "c0000000-0000-4000-8000-000000000001"
        );

        // Values are invariant strings because attribute arguments cannot be decimals. The last
        // row is an over-precision token that a plain decimal conversion would round to the
        // valid 0.00000001.
        [Theory]
        [InlineData("0.00000001", true, "0.00000001")]
        [InlineData("9999999999.99999999", true, "9999999999.99999999")]
        [InlineData("-9999999999.99999999", true, "-9999999999.99999999")]
        [InlineData("1.500000000", true, "1.5")]
        [InlineData("0.000000001", false, null)]
        [InlineData("10000000000", false, null)]
        [InlineData("1e5", false, null)]
        [InlineData("0.000000010000000000000000000001", false, null)]
        public void TryParseThresholdToken_Token_ShouldMatchDomain(
            string token,
            bool expectedOk,
            string? expectedValue
        )
        {
            // Arrange
            byte[] utf8Token = Encoding.UTF8.GetBytes(token);
            decimal? expected = ParseOrNull(expectedValue);

            // Act
            bool accepted = AlertNumber.TryParseThresholdToken(utf8Token, out decimal value);
            decimal? acceptedValue = accepted ? value : null;

            // Assert
            Assert.Equal((expectedOk, expected), (accepted, acceptedValue));
        }

        // Bound as MVC binds a request body. A null literal binds null; a quoted number, an
        // exponent after an integer or a fraction (either case, signed or not) and an
        // over-precision token fail binding instead of being rounded.
        [Theory]
        [InlineData("0.00000001", true, "0.00000001")]
        [InlineData("9999999999.99999999", true, "9999999999.99999999")]
        [InlineData("-9999999999.99999999", true, "-9999999999.99999999")]
        [InlineData("1.500000000", true, "1.5")]
        [InlineData("null", true, null)]
        [InlineData("\"1.5\"", false, null)]
        [InlineData("1e5", false, null)]
        [InlineData("1.5e3", false, null)]
        [InlineData("1.5E+3", false, null)]
        [InlineData("0.25e-2", false, null)]
        [InlineData("0.000000010000000000000000000001", false, null)]
        public void Converter_ThresholdToken_ShouldBindExactly(
            string token,
            bool expectedBound,
            string? expectedValue
        )
        {
            // Arrange
            string body = "{\"threshold\":" + token + "}";
            decimal? expected = ParseOrNull(expectedValue);

            // Act and Assert
            if (!expectedBound)
            {
                Assert.Throws<JsonException>(
                    () => JsonSerializer.Deserialize<CreateAlertDTO>(body, WireOptions)
                );
                return;
            }

            CreateAlertDTO? bound = JsonSerializer.Deserialize<CreateAlertDTO>(body, WireOptions);
            Assert.Equal(expected, bound!.Threshold);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("-1")]
        public void IsValidThreshold_TargetPriceNotPositive_ShouldBeInvalid(string threshold)
        {
            // Arrange
            decimal value = decimal.Parse(threshold, CultureInfo.InvariantCulture);

            // Act
            bool valid = AlertNumber.IsValidThreshold(AlertType.TARGET_PRICE, value);

            // Assert
            Assert.False(valid);
        }

        // The remaining branches: inside the DECIMAL(18, 8) domain a positive TARGET_PRICE and a
        // PROFIT_LOSS of any sign are valid; outside it, or for an undefined type, nothing is.
        [Theory]
        [InlineData(AlertType.TARGET_PRICE, "0.00000001", true)]
        [InlineData(AlertType.TARGET_PRICE, "9999999999.99999999", true)]
        [InlineData(AlertType.PROFIT_LOSS, "0", true)]
        [InlineData(AlertType.PROFIT_LOSS, "-9999999999.99999999", true)]
        [InlineData(AlertType.TARGET_PRICE, "10000000000", false)]
        [InlineData(AlertType.PROFIT_LOSS, "-10000000000", false)]
        [InlineData(AlertType.PROFIT_LOSS, "0.000000001", false)]
        [InlineData((AlertType)99, "1", false)]
        public void IsValidThreshold_TypeAndValue_ShouldMatchDomain(
            AlertType type,
            string threshold,
            bool expected
        )
        {
            // Arrange
            decimal value = decimal.Parse(threshold, CultureInfo.InvariantCulture);

            // Act
            bool valid = AlertNumber.IsValidThreshold(type, value);

            // Assert
            Assert.Equal(expected, valid);
        }

        // de-DE writes a comma decimal separator and a period group separator, so only the
        // invariant, ungrouped, exponent-free format yields these strings under it.
        [Theory]
        [InlineData("1.500000000", "1.5")]
        [InlineData("-9999999999.99999999", "-9999999999.99999999")]
        [InlineData("0.00000001", "0.00000001")]
        [InlineData("1234567.00", "1234567")]
        public void ToWire_Value_ShouldNormalize(string value, string expected)
        {
            // Arrange
            decimal number = decimal.Parse(value, CultureInfo.InvariantCulture);
            CultureInfo original = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            try
            {
                // Act
                string wire = AlertNumber.ToWire(number);

                // Assert
                Assert.Equal(expected, wire);
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        // de-DE reads a period as its group separator, which the wire styles do not allow, so
        // only the invariant culture reads these strings back as the exact decimals.
        [Theory]
        [InlineData("1.5")]
        [InlineData("-9999999999.99999999")]
        [InlineData("99999999999999999999.99999999")]
        [InlineData("0.00000001")]
        public void FromWire_WireText_ShouldParseUnderNonInvariantCulture(string wire)
        {
            // Arrange
            decimal expected = decimal.Parse(wire, CultureInfo.InvariantCulture);
            CultureInfo original = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            try
            {
                // Act
                decimal value = AlertNumber.FromWire(wire);

                // Assert
                Assert.Equal(expected, value);
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        // Each row follows an observed value as the evaluator handles it: rounded to 8 places
        // with midpoints away from zero, checked against the 20-integer-digit domain, and sent
        // through the wire format, which returns the identical decimal.
        [Theory]
        [InlineData("99999999999999999999.99999999", "99999999999999999999.99999999", true)]
        [InlineData("-99999999999999999999.99999999", "-99999999999999999999.99999999", true)]
        [InlineData("100000000000000000000", "100000000000000000000", false)]
        [InlineData("1.000000005", "1.00000001", true)]
        [InlineData("-1.000000005", "-1.00000001", true)]
        public void TriggerValue_Domain_ShouldMatch(
            string observed,
            string expectedRounded,
            bool expectedValid
        )
        {
            // Arrange
            decimal value = decimal.Parse(observed, CultureInfo.InvariantCulture);
            decimal rounded = decimal.Parse(expectedRounded, CultureInfo.InvariantCulture);

            // Act
            decimal triggerValue = AlertNumber.RoundTriggerValue(value);
            bool valid = AlertNumber.IsValidTriggerValue(triggerValue);
            decimal fromWire = AlertNumber.FromWire(AlertNumber.ToWire(triggerValue));

            // Assert
            Assert.Equal((rounded, expectedValid, rounded), (triggerValue, valid, fromWire));
        }

        // A missing wire value never reads as 0. Without the null check, decimal.Parse would
        // reject null with an ArgumentNullException instead.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void FromWire_MissingValue_ShouldThrowFormatException(string? text)
        {
            // Act and Assert
            Assert.Throws<FormatException>(() => AlertNumber.FromWire(text));
        }

        // A ninth fractional digit is outside DECIMAL(28, 8) until RoundTriggerValue removes it.
        [Theory]
        [InlineData("1.000000005")]
        [InlineData("-0.000000001")]
        public void IsValidTriggerValue_MoreThanEightFractionDigits_ShouldBeInvalid(string value)
        {
            // Arrange
            decimal unrounded = decimal.Parse(value, CultureInfo.InvariantCulture);

            // Act
            bool valid = AlertNumber.IsValidTriggerValue(unrounded);

            // Assert
            Assert.False(valid);
        }

        // Called directly. The JSON reader rejects the malformed numbers before the converter runs.
        // The exponent rows are valid JSON numbers that do reach the converter, so
        // Converter_ThresholdToken_ShouldBindExactly binds them as well.
        [Theory]
        [InlineData("")]
        [InlineData("-")]
        [InlineData("01")]
        [InlineData("-01")]
        [InlineData("00")]
        [InlineData("1.")]
        [InlineData("-1.")]
        [InlineData("0.")]
        [InlineData(".5")]
        [InlineData("-.5")]
        [InlineData("1.5e3")]
        [InlineData("1.5E+3")]
        [InlineData("0.25e-2")]
        public void TryParseThresholdToken_MalformedToken_ShouldReject(string token)
        {
            // Arrange
            byte[] utf8Token = Encoding.UTF8.GetBytes(token);

            // Act
            bool accepted = AlertNumber.TryParseThresholdToken(utf8Token, out _);

            // Assert
            Assert.False(accepted);
        }

        // Values are strings because attribute arguments cannot be decimals; parsing them keeps
        // every row exact. Trailing fractional zeros are removed before the 8-digit limit applies,
        // even more of them than a decimal can hold.
        [Theory]
        [InlineData("5.0", "5")]
        [InlineData("5.000000000000000000000000000000000000", "5")]
        [InlineData("9999999999.99999999000000000000000000000", "9999999999.99999999")]
        [InlineData("-0.1000000000000000000000000000000", "-0.1")]
        public void TryParseThresholdToken_ZeroPaddedFraction_ShouldAcceptExactValue(
            string token,
            string expected
        )
        {
            // Arrange
            byte[] utf8Token = Encoding.UTF8.GetBytes(token);
            decimal expectedValue = decimal.Parse(expected, CultureInfo.InvariantCulture);

            // Act
            bool accepted = AlertNumber.TryParseThresholdToken(utf8Token, out decimal value);

            // Assert
            Assert.Equal((true, expectedValue), (accepted, value));
        }

        // Canonical zero has no sign bit and scale 0; decimal equality alone cannot tell it apart
        // from -0 or 0.000.
        [Theory]
        [InlineData("0")]
        [InlineData("-0")]
        [InlineData("-0.0")]
        [InlineData("0.000")]
        [InlineData("-0.00000000000")]
        public void TryParseThresholdToken_ZeroToken_ShouldReturnCanonicalZero(string token)
        {
            // Arrange
            byte[] utf8Token = Encoding.UTF8.GetBytes(token);

            // Act
            bool accepted = AlertNumber.TryParseThresholdToken(utf8Token, out decimal value);

            // Assert
            Assert.Equal(
                (true, 0m, (byte)0, false),
                (accepted, value, value.Scale, decimal.IsNegative(value))
            );
        }

        [Theory]
        [InlineData("-0")]
        [InlineData("-0.000")]
        [InlineData("0.000")]
        public void ToCreateRequest_ParsedZeroToken_ShouldSendCanonicalZero(string token)
        {
            // Arrange
            bool accepted = AlertNumber.TryParseThresholdToken(
                Encoding.UTF8.GetBytes(token),
                out decimal threshold
            );

            // Act
            string wireThreshold = AlertMapper
                .ToCreateRequest(
                    FixedAccountId,
                    AlertType.PROFIT_LOSS,
                    FixedInstrumentId,
                    AlertDirection.ABOVE,
                    threshold
                )
                .Threshold;

            // Assert
            Assert.Equal((true, "0"), (accepted, wireThreshold));
        }

        [Theory]
        [InlineData("-0")]
        [InlineData("-0.000")]
        [InlineData("0.000")]
        public void Serialize_BoundZeroThreshold_ShouldWriteCanonicalZero(string token)
        {
            // Arrange
            CreateAlertDTO? bound = JsonSerializer.Deserialize<CreateAlertDTO>(
                "{\"threshold\":" + token + "}",
                WireOptions
            );

            // Act
            string json = JsonSerializer.Serialize(bound, WireOptions);
            using JsonDocument written = JsonDocument.Parse(json);
            string rawThreshold = written.RootElement.GetProperty("threshold").GetRawText();

            // Assert
            Assert.Equal("0", rawThreshold);
        }

        [Theory]
        [InlineData("9999999999.99999999")]
        [InlineData("-9999999999.99999999")]
        [InlineData("0.00000001")]
        public void Deserialize_SegmentedBoundaryThreshold_ShouldBindExactly(string number)
        {
            // Arrange
            decimal expected = decimal.Parse(number, CultureInfo.InvariantCulture);
            Utf8JsonReader reader = new(SplitInsideThreshold(number));

            // Act
            CreateAlertDTO? bound = JsonSerializer.Deserialize<CreateAlertDTO>(
                ref reader,
                WireOptions
            );

            // Assert
            Assert.Equal(expected, bound?.Threshold);
        }

        // An over-precision token that a decimal conversion would round to the valid 0.00000001,
        // and one integer digit beyond the domain.
        [Theory]
        [InlineData("0.000000010000000000000000000001")]
        [InlineData("10000000000")]
        public void Deserialize_SegmentedOutOfDomainThreshold_ShouldThrowJsonException(
            string number
        )
        {
            // Arrange
            ReadOnlySequence<byte> body = SplitInsideThreshold(number);

            // Act and Assert
            Assert.Throws<JsonException>(() =>
            {
                Utf8JsonReader reader = new(body);
                _ = JsonSerializer.Deserialize<CreateAlertDTO>(ref reader, WireOptions);
            });
        }

        // Each row gives the token's segments, so a rule can break at, inside or right after a
        // cut; empty segments are skipped. A rejected token leaves the value 0.
        [Theory]
        [InlineData(new[] { "9999999999", ".", "99999999" }, true, "9999999999.99999999")]
        [InlineData(new[] { "-", "9999999999.9999999", "9" }, true, "-9999999999.99999999")]
        [InlineData(new[] { "0.0000", "0001" }, true, "0.00000001")]
        [InlineData(new[] { "1.5", "00000", "0000" }, true, "1.5")]
        [InlineData(new[] { "", "1", "", ".5", "" }, true, "1.5")]
        [InlineData(new[] { "1000000", "0000" }, false, null)]
        [InlineData(new[] { "0.00000000", "1" }, false, null)]
        [InlineData(new[] { "1.", "5e", "3" }, false, null)]
        [InlineData(new[] { "1.5", "E+3" }, false, null)]
        [InlineData(new[] { "0.2", "5e-2" }, false, null)]
        [InlineData(new[] { "0", "1" }, false, null)]
        [InlineData(new[] { "1", "." }, false, null)]
        [InlineData(new[] { "-" }, false, null)]
        [InlineData(new[] { "", "" }, false, null)]
        [InlineData(new string[0], false, null)]
        public void TryParseThresholdToken_SegmentedToken_ShouldMatchDomain(
            string[] segments,
            bool expectedOk,
            string? expectedValue
        )
        {
            // Arrange
            ReadOnlySequence<byte> utf8Token = Segments(segments);
            decimal expected = ParseOrNull(expectedValue) ?? 0m;

            // Act
            bool accepted = AlertNumber.TryParseThresholdToken(utf8Token, out decimal value);

            // Assert
            Assert.Equal((expectedOk, expected), (accepted, value));
        }

        // A fractional tail of 200,000 zeros, cut into many segments: zeros past the eighth place
        // are skipped wherever the cuts fall, and any other byte after them still rejects.
        [Theory]
        [InlineData("1.5", "", 7, true, "1.5")]
        [InlineData("9999999999.99999999", "", 4096, true, "9999999999.99999999")]
        [InlineData("-0.", "", 13, true, "0")]
        [InlineData("1.5", "1", 7, false, null)]
        [InlineData("0.", "1", 4096, false, null)]
        [InlineData("1.5", "e3", 7, false, null)]
        public void TryParseThresholdToken_LongZeroTailAcrossSegments_ShouldMatchDomain(
            string head,
            string tail,
            int segmentLength,
            bool expectedOk,
            string? expectedValue
        )
        {
            // Arrange
            string token = head + new string('0', 200_000) + tail;
            ReadOnlySequence<byte> utf8Token = Segments(
                token.Chunk(segmentLength).Select(part => new string(part))
            );
            decimal expected = ParseOrNull(expectedValue) ?? 0m;

            // Act
            bool accepted = AlertNumber.TryParseThresholdToken(utf8Token, out decimal value);

            // Assert
            Assert.True(utf8Token.Length > 200_000 && !utf8Token.IsSingleSegment);
            Assert.Equal((expectedOk, expected), (accepted, value));
        }

        // The converter reads a long token in the reader's own segments: binding it allocates
        // nothing near the token's 200,003 bytes, which copying it into one array would.
        [Fact]
        public void Read_SegmentedLongZeroTail_ShouldBindWithoutCopyingToken()
        {
            // Arrange
            string body = "{\"threshold\":1.5" + new string('0', 200_000) + "}";
            ReadOnlySequence<byte> utf8Body = Segments(
                body.Chunk(4096).Select(part => new string(part))
            );
            Utf8JsonReader reader = new(utf8Body);
            Assert.True(reader.Read() && reader.Read() && reader.Read());
            Assert.True(reader.HasValueSequence);
            // Run the read path once, so the measured call allocates nothing of its first run.
            Utf8JsonReader warmUp = reader;
            _ = Converter.Read(ref warmUp, typeof(decimal?), WireOptions);

            // Act
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            decimal? value = Converter.Read(ref reader, typeof(decimal?), WireOptions);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

            // Assert
            Assert.Equal(1.5m, value);
            Assert.InRange(allocated, 0, 1024);
        }

        // The serializer never hands a null token to this converter, so only a direct call
        // reaches its null branch.
        [Fact]
        public void Read_NullToken_ShouldReturnNull()
        {
            // Arrange
            Utf8JsonReader reader = new("null"u8);
            reader.Read();

            // Act
            decimal? value = Converter.Read(ref reader, typeof(decimal?), WireOptions);

            // Assert
            Assert.Null(value);
        }

        [Fact]
        public void Deserialize_ExplicitNullThreshold_ShouldBindNull()
        {
            // Arrange
            const string body = "{\"threshold\":null}";

            // Act
            CreateAlertDTO? bound = JsonSerializer.Deserialize<CreateAlertDTO>(body, WireOptions);

            // Assert
            Assert.Null(bound!.Threshold);
        }

        // A null row writes the JSON null literal; every other row a number token, never a string.
        [Theory]
        [InlineData("1.500000000", "1.5")]
        [InlineData("-9999999999.99999999", "-9999999999.99999999")]
        [InlineData("0.00000001", "0.00000001")]
        [InlineData("0.000", "0")]
        [InlineData(null, "null")]
        public void Write_Value_ShouldWriteCanonicalUnquotedToken(string? value, string expected)
        {
            // Arrange
            decimal? threshold = value is null
                ? null
                : decimal.Parse(value, CultureInfo.InvariantCulture);
            ArrayBufferWriter<byte> buffer = new();
            using Utf8JsonWriter writer = new(buffer);

            // Act
            Converter.Write(writer, threshold, WireOptions);
            writer.Flush();

            // Assert
            Assert.Equal(expected, Encoding.UTF8.GetString(buffer.WrittenSpan));
        }

        private static decimal? ParseOrNull(string? text)
        {
            return text is null ? null : decimal.Parse(text, CultureInfo.InvariantCulture);
        }

        // Builds {"threshold":<number>} as three segments that cut the number text twice, so its
        // token spans every segment and the reader exposes it only through ValueSequence.
        private static ReadOnlySequence<byte> SplitInsideThreshold(string number)
        {
            if (number.Length < 3)
            {
                throw new ArgumentException(
                    "Cutting the number twice needs at least 3 characters.",
                    nameof(number)
                );
            }

            int firstCut = number.Length / 3;
            int secondCut = (2 * number.Length) / 3;
            BufferSegment first = new(
                Encoding.UTF8.GetBytes("{\"threshold\":" + number[..firstCut])
            );
            BufferSegment last = first
                .Append(Encoding.UTF8.GetBytes(number[firstCut..secondCut]))
                .Append(Encoding.UTF8.GetBytes(number[secondCut..] + "}"));
            ReadOnlySequence<byte> body = new(first, 0, last, last.Memory.Length);

            // A token inside one segment would let a reader of ValueSpan alone pass.
            Utf8JsonReader probe = new(body);
            bool numberSpansSegments = false;
            while (probe.Read())
            {
                if (probe.TokenType == JsonTokenType.Number)
                {
                    numberSpansSegments = probe.HasValueSequence;
                }
            }

            if (!numberSpansSegments)
            {
                throw new InvalidOperationException("The threshold token must span the segments.");
            }

            return body;
        }

        // The parts as consecutive segments of one sequence, empty parts included; no parts give
        // the empty sequence.
        private static ReadOnlySequence<byte> Segments(IEnumerable<string> parts)
        {
            BufferSegment? first = null;
            BufferSegment? last = null;
            foreach (string part in parts)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(part);
                if (last is null)
                {
                    first = new BufferSegment(bytes);
                    last = first;
                }
                else
                {
                    last = last.Append(bytes);
                }
            }

            return first is null || last is null
                ? ReadOnlySequence<byte>.Empty
                : new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        private sealed class BufferSegment : ReadOnlySequenceSegment<byte>
        {
            public BufferSegment(ReadOnlyMemory<byte> memory)
            {
                Memory = memory;
            }

            public BufferSegment Append(ReadOnlyMemory<byte> memory)
            {
                BufferSegment next = new(memory) { RunningIndex = RunningIndex + Memory.Length };
                Next = next;
                return next;
            }
        }
    }
}
