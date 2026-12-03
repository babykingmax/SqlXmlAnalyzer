using System.IO;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Services;
using SqlXmlAnalyzer.CLI;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Tests.Application;

public sealed class InputCollectionFailureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Collect_WhenLazyFileEnumerationFails_DoesNotReturnPartialList(bool denied)
    {
        Exception failure = denied ? new UnauthorizedAccessException("synthetic denied") : new IOException("synthetic I/O failure");
        IEnumerable<string> Files(string _)
        {
            yield return "already-read.sqlplan";
            throw failure;
        }
        Action collect = () => InputFileCollector.Collect("root", [".sqlplan"], null, default,
            Files, _ => [], _ => FileAttributes.Directory);
        var error = collect.Should().Throw<IOException>().WithMessage("INPUT_COLLECTION_INCOMPLETE*").Which;
        error.InnerException.Should().BeSameAs(failure);
        ExceptionPolicy.IsExpected(error).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Collect_WhenChildEnumerationOrMetadataFails_DoesNotReportSuccess(bool metadata)
    {
        var failure = new IOException("synthetic storage failure");
        IEnumerable<string> Children(string _)
        {
            yield return "child";
            if (!metadata) throw failure;
        }
        Action collect = () => InputFileCollector.Collect("root", [".sqlplan"], null, default,
            _ => ["ok.sqlplan"], Children, path => metadata && path == "child" ? throw failure : FileAttributes.Directory);
        collect.Should().Throw<IOException>().WithMessage("INPUT_COLLECTION_INCOMPLETE*").Which.InnerException.Should().BeSameAs(failure);
    }

    [Fact]
    public void Collect_WhenRootProbeFails_DoesNotTreatItAsAnEmptyDirectory()
    {
        Action collect = () => InputFileCollector.Collect("root", [".sqlplan"], null, default,
            _ => [], _ => [], _ => throw new UnauthorizedAccessException());
        collect.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    public void Collect_WhenCanceledDuringEnumeration_PreservesCancellation()
    {
        using var cancel = new CancellationTokenSource();
        IEnumerable<string> Files(string _)
        {
            yield return "first.sqlplan";
            cancel.Cancel();
            yield return "second.sqlplan";
        }
        Action collect = () => InputFileCollector.Collect("root", [".sqlplan"], null, cancel.Token,
            Files, _ => [], _ => FileAttributes.Directory);
        collect.Should().Throw<OperationCanceledException>();
    }

    [Theory]
    [InlineData("json")]
    [InlineData("junit")]
    [InlineData("console")]
    public void Cli_WhenCollectionFails_ReturnsFailureAndNoPassingReport(string format)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output); Console.SetError(error);
            int exit = Program.RunCore(["--path", Path.GetTempPath(), "--format", format], default,
                (_, _, _) => throw new IOException("INPUT_COLLECTION_INCOMPLETE: synthetic"));
            exit.Should().Be(1);
        }
        finally { Logger.Flush(); Console.SetOut(previousOut); Console.SetError(previousError); }
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("INPUT_COLLECTION_INCOMPLETE").And.NotContain("[CRITICAL]");
    }
}
