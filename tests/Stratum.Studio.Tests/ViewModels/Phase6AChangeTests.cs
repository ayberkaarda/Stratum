using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Sessions;
using Stratum.Studio.Services.Writes;
using Stratum.Studio.Tests.Infrastructure;
using Stratum.Studio.Tests.Services;
using Stratum.Studio.ViewModels.Connection;
using Stratum.Studio.ViewModels.Keys;

namespace Stratum.Studio.Tests.ViewModels;

public sealed class Phase6AChangeTests
{
    private static readonly string[] InvalidSizes = ["garbage", "1 XB", "0.1 B", "9223372036854775808 B", "-1 KiB"];

    [Fact]
    public Task Size_options_display_units_round_trip_and_flag_invalid_input() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        OptionsEditorViewModel options = new(fixture.Session);
        OptionFieldViewModel[] sizes = options.Groups.SelectMany(group => group.Fields).Where(field => field.Kind == OptionFieldKind.Bytes).ToArray();
        Assert.Equal(8, sizes.Length);
        Assert.All(sizes, field =>
        {
            Assert.EndsWith(field.Name == "DataBlockBytes" ? " KiB" : " MiB", field.Text, StringComparison.Ordinal);
            Assert.True(field.TryRead(out object? value));
            Assert.Equal(typeof(DatabaseOptionsModel).GetProperty(field.Name)!.GetValue(DatabaseOptionsModel.Default), value);
            Assert.False(field.IsChanged);
        });
        OptionFieldViewModel memTable = sizes.Single(field => field.Name == "MemTableBytes");
        OptionFieldViewModel block = sizes.Single(field => field.Name == "DataBlockBytes");
        Assert.Equal("32 MiB", memTable.Text);
        Assert.Equal("4 KiB", block.Text);
        memTable.Text = "32.00000095367431640625 MiB";
        block.Text = "4.5 KiB";
        Assert.Equal(33554433, options.TryBuild()?.MemTableBytes);
        Assert.Equal(4608, options.TryBuild()?.DataBlockBytes);
        foreach (string invalid in InvalidSizes)
        {
            memTable.Text = invalid;
            Assert.True(memTable.HasErrors);
            Assert.Null(options.TryBuild());
        }
        options.ResetCommand.Execute(null);
        Assert.Equal("32 MiB", memTable.Text);
        Assert.Equal("4 KiB", block.Text);
        Assert.Equal(0, options.InvalidCount);
        Assert.Equal(DatabaseOptionsModel.Default, options.TryBuild());
    });

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(33554433L, "33554433 B")]
    [InlineData(long.MaxValue, "9223372036854775807 B")]
    [InlineData(1073741824L, "1 GiB")]
    public void Size_display_preserves_exact_bytes(long bytes, string text)
    {
        OptionFieldViewModel field = new("Size", OptionFieldKind.Bytes, bytes);
        Assert.Equal(text, field.Text);
        Assert.True(field.TryRead(out object? value));
        Assert.Equal(bytes, Assert.IsType<long>(value));
        Assert.False(field.IsChanged);
    }

    [Fact]
    public Task Prefix_extractor_shows_none_until_configured() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        OptionsEditorViewModel options = new(fixture.Session);
        OptionFieldViewModel prefix = options.Groups.SelectMany(group => group.Fields).Single(field => field.Name == "PrefixExtractor");
        Assert.True(prefix.IsReadOnly);
        Assert.Equal("none", prefix.Text);
        options.SetContext(OpenMode.OpenExisting, "example.prefix");
        Assert.Equal("example.prefix", prefix.Text);
        options.SetContext(OpenMode.OpenExisting, null);
        Assert.Equal("none", prefix.Text);
        options.SetContext(OpenMode.CreateNew, string.Empty);
        Assert.Equal("none", prefix.Text);
    });

    [Fact]
    public Task Immutable_memtable_limit_belongs_to_write_path() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        OptionsEditorViewModel options = new(fixture.Session);
        OptionFieldViewModel field = Assert.Single(options.Groups.Single(group => group.Title == "Write path").Fields, field => field.Name == "MaxImmutableMemTables");
        Assert.DoesNotContain(options.Groups.Single(group => group.Title == "Stall thresholds").Fields, field => field.Name == "MaxImmutableMemTables");
        field.Text = "3";
        Assert.Equal(3, options.TryBuild()?.MaxImmutableMemTables);
    });

    [Fact]
    public Task Pending_delete_size_is_unknown_and_empty_put_size_is_zero() => Headless.RunAsync(async () =>
    {
        await using ServiceDatabase fixture = new();
        PendingBatchViewModel batch = new(fixture.Writer, () => Task.CompletedTask);
        batch.SetCanWrite(true);
        batch.Add(new(BatchOperationKind.Delete, "key"u8.ToArray(), ReadOnlyMemory<byte>.Empty), ByteEncoding.Utf8);
        batch.Add(new(BatchOperationKind.Put, "key"u8.ToArray(), ReadOnlyMemory<byte>.Empty), ByteEncoding.Utf8);
        Assert.Equal("—", batch.Operations[0].SizeText);
        Assert.True(batch.Operations[0].IsDelete);
        Assert.Equal("0 B", batch.Operations[1].SizeText);
        Assert.False(batch.Operations[1].IsDelete);
    });
}
