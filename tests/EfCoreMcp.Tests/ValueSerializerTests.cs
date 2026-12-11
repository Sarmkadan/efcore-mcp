using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using EfCoreMcp.Core.Services;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Covers <see cref="ValueSerializer"/>: formatting of common CLR types, truncation boundaries and bounded enumeration.
/// Numeric and temporal cases run under de-DE so that a culture-sensitive formatter would produce ',' and fail.
/// </summary>
public sealed class ValueSerializerTests
{
    private static readonly CultureInfo German = new("de-DE");

    private static void InGermanCulture(Action assertions)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = German;
        try
        {
            // Guard against the test silently passing if de-DE is unavailable (e.g. invariant globalization mode).
            Assert.Equal("1234,5", (1234.5).ToString(CultureInfo.CurrentCulture));
            assertions();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Serialize_Decimal_UsesDotUnderGermanCulture()
    {
        InGermanCulture(() => Assert.Equal("1234.5", ValueSerializer.Serialize(1234.5m)));
    }

    [Fact]
    public void Serialize_Double_UsesDotUnderGermanCulture()
    {
        InGermanCulture(() => Assert.Equal("-0.25", ValueSerializer.Serialize(-0.25d)));
    }

    [Fact]
    public void Serialize_Float_UsesDotUnderGermanCulture()
    {
        InGermanCulture(() => Assert.Equal("3.5", ValueSerializer.Serialize(3.5f)));
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Serialize_DateTime_UsesRoundTripFormatForKind(DateTimeKind kind)
    {
        InGermanCulture(() =>
        {
            var original = new DateTime(2026, 1, 2, 3, 4, 5, 6, kind).AddTicks(7);

            var text = ValueSerializer.Serialize(original);

            Assert.Equal(original.ToString("O", CultureInfo.InvariantCulture), text);
            var parsed = DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            Assert.Equal(original, parsed);
            Assert.Equal(original.Kind, parsed.Kind);
        });
    }

    [Fact]
    public void Serialize_DateTimeUtc_ReturnsIsoWithZSuffix()
    {
        var value = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        Assert.Equal("2026-01-02T03:04:05.0000000Z", ValueSerializer.Serialize(value));
    }

    [Fact]
    public void Serialize_DateTimeUnspecified_ReturnsIsoWithoutSuffix()
    {
        var value = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);

        Assert.Equal("2026-01-02T03:04:05.0000000", ValueSerializer.Serialize(value));
    }

    [Fact]
    public void Serialize_DateTimeOffset_UsesRoundTripFormatWithOffset()
    {
        InGermanCulture(() =>
        {
            var original = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2));

            var text = ValueSerializer.Serialize(original);

            Assert.Equal("2026-01-02T03:04:05.0000000+02:00", text);
            Assert.Equal(original, DateTimeOffset.ParseExact(text, "O", CultureInfo.InvariantCulture));
        });
    }

    [Fact]
    public void Serialize_DateOnly_UsesIsoDate()
    {
        Assert.Equal("2026-01-02", ValueSerializer.Serialize(new DateOnly(2026, 1, 2)));
    }

    [Fact]
    public void Serialize_TimeOnly_UsesRoundTripFormat()
    {
        InGermanCulture(() =>
            Assert.Equal("03:04:05.0000000", ValueSerializer.Serialize(new TimeOnly(3, 4, 5))));
    }

    [Fact]
    public void Serialize_TimeSpan_UsesConstantFormat()
    {
        InGermanCulture(() =>
            Assert.Equal("1.02:03:04.5000000", ValueSerializer.Serialize(new TimeSpan(1, 2, 3, 4, 500))));
    }

    [Fact]
    public void Serialize_StringAtMaxLength_IsNotTruncated()
    {
        var value = new string('a', ValueSerializer.MaxStringLength);

        Assert.Equal(value, ValueSerializer.Serialize(value));
    }

    [Fact]
    public void Serialize_StringOneOverMaxLength_IsTruncatedWithSuffix()
    {
        var value = new string('a', ValueSerializer.MaxStringLength + 1);

        var expected = new string('a', ValueSerializer.MaxStringLength) + "...(truncated)";
        Assert.Equal(expected, ValueSerializer.Serialize(value));
    }

    [Fact]
    public void Serialize_ByteArrayAtMaxLength_IsNotTruncated()
    {
        var bytes = new byte[ValueSerializer.MaxByteArrayLength];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)i;
        }

        Assert.Equal(Convert.ToBase64String(bytes), ValueSerializer.Serialize(bytes));
    }

    [Fact]
    public void Serialize_ByteArrayOneOverMaxLength_IsTruncatedWithPrefixAndSuffix()
    {
        var bytes = new byte[ValueSerializer.MaxByteArrayLength + 1];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)i;
        }

        var head = new byte[ValueSerializer.MaxByteArrayLength];
        Array.Copy(bytes, head, head.Length);
        var expected = $"byte[{bytes.Length}]={Convert.ToBase64String(head)}...(truncated)";
        Assert.Equal(expected, ValueSerializer.Serialize(bytes));
    }

    [Fact]
    public void Serialize_ArrayAtMaxCollectionSize_ListsItems()
    {
        var values = new int[ValueSerializer.MaxCollectionSize];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = i;
        }

        var text = ValueSerializer.Serialize(values);

        Assert.Equal("[" + string.Join(", ", values) + "]", text);
    }

    [Fact]
    public void Serialize_ArrayOneOverMaxCollectionSize_ReturnsCountOnly()
    {
        var values = new int[ValueSerializer.MaxCollectionSize + 1];

        Assert.Equal($"[{values.Length} items]...", ValueSerializer.Serialize(values));
    }

    [Fact]
    public void Serialize_EmptyArray_ReturnsEmptyBrackets()
    {
        Assert.Equal("[]", ValueSerializer.Serialize(Array.Empty<int>()));
    }

    [Fact]
    public void Serialize_NestedArrays_SerializeRecursively()
    {
        object?[] value =
        {
            new object?[] { 1, 2 },
            new object?[0],
            "x",
            null,
            DBNull.Value,
        };

        Assert.Equal("[[1, 2], [], x, null, null]", ValueSerializer.Serialize(value));
    }

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public void Serialize_Bool_IsLowerCase(bool value, string expected)
    {
        Assert.Equal(expected, ValueSerializer.Serialize(value));
    }

    [Fact]
    public void Serialize_Guid_UsesHyphenatedLowerCaseForm()
    {
        var value = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");

        Assert.Equal("0f8fad5b-d9cb-469f-a165-70867728950e", ValueSerializer.Serialize(value));
    }

    [Fact]
    public void Serialize_Null_ReturnsNullLiteral()
    {
        Assert.Equal("null", ValueSerializer.Serialize(null));
    }

    [Fact]
    public void Serialize_DBNull_ReturnsNullLiteral()
    {
        Assert.Equal("null", ValueSerializer.Serialize(DBNull.Value));
    }

    [Fact]
    public void Serialize_LazySequence_IsEnumeratedOnceAndMaterialized()
    {
        var yielded = 0;
        IEnumerable<object?> lazy = Lazy(3, () => yielded++);

        var text = ValueSerializer.Serialize(lazy);

        Assert.Equal("[1, 2, 3]", text);
        Assert.Equal(3, yielded);
    }

    [Fact]
    public void Serialize_LazySequenceLongerThanLimit_StopsAfterMaxCollectionSizePlusOne()
    {
        var yielded = 0;
        IEnumerable<object?> lazy = Lazy(1000, () => yielded++);

        var text = ValueSerializer.Serialize(lazy);

        Assert.Equal($"[{ValueSerializer.MaxCollectionSize + 1}+ items]...", text);
        Assert.Equal(ValueSerializer.MaxCollectionSize + 1, yielded);
    }

    [Fact]
    public async Task Serialize_InfiniteSequence_Terminates()
    {
        var task = Task.Run(() => ValueSerializer.Serialize(Infinite()));

        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(task, completed);
        Assert.Equal($"[{ValueSerializer.MaxCollectionSize + 1}+ items]...", await task);
    }

    [Fact]
    public void Serialize_CollectionLongerThanLimit_ReportsExactCount()
    {
        var list = new List<object?>();
        for (var i = 0; i < 150; i++)
        {
            list.Add(i);
        }

        Assert.Equal("[150 items]...", ValueSerializer.Serialize(list));
    }

    private static IEnumerable<object?> Lazy(int count, Action onYield)
    {
        for (var i = 1; i <= count; i++)
        {
            onYield();
            yield return i;
        }
    }

    private static IEnumerable<object?> Infinite()
    {
        for (var i = 0; ; i++)
        {
            yield return i;
        }
    }
}
