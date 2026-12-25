using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;
using VerifyCS = Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerVerifier<
    CancelCop.Analyzer.SwallowedCancellationAnalyzer,
    Microsoft.CodeAnalysis.Testing.DefaultVerifier>;

namespace CancelCop.Analyzer.Tests;

public class SwallowedCancellationEarlierCatchTests
{
    private const string Harness = @"
using System;
using System.Threading;
using System.Threading.Tasks;

public class TestClass
{
    private Task DoAsync(CancellationToken token) => Task.CompletedTask;
    private void Log(Exception ex) { }
";

    [Fact]
    public async Task EarlierFilteredCancellationCatchThatRethrows_ShouldNotReportDiagnostic()
    {
        // The issue #168 shape: cancellation is caught and rethrown when the token is cancelled,
        // so the broad catch below only handles other failures.
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }
}";

        await VerifyCS.VerifyAnalyzerAsync(test);
    }

    [Fact]
    public async Task EarlierUnfilteredCancellationCatchThatRethrows_ShouldNotReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }
}";

        await VerifyCS.VerifyAnalyzerAsync(test);
    }

    [Fact]
    public async Task EarlierCatchWithFilterThatExcludesCancellation_ShouldStillReportDiagnostic()
    {
        // The earlier handler filters on a different exception type, so it cannot catch
        // cancellation; the broad catch below still swallows it.
        var test = Harness + @"
    private void MayThrow() { }

    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithParenthesizedFilterThatExcludesCancellation_ShouldStillReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when ((ex is InvalidOperationException))
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithNegatedTypeTestThatExcludesCancellation_ShouldStillReportDiagnostic()
    {
        // !(ex is OperationCanceledException) rejects cancellation, so the broad catch below
        // still swallows it.
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException))
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithNegatedTypeTestThatCanCatchCancellation_ShouldNotReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (!(ex is InvalidOperationException))
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }
}";

        await VerifyCS.VerifyAnalyzerAsync(test);
    }

    [Fact]
    public async Task EarlierCatchWithNegatedSubtypeFilterThatCanCatchCancellation_ShouldStillReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (!(ex is TaskCanceledException))
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithNegatedSubtypePatternThatCanCatchCancellation_ShouldStillReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is not TaskCanceledException)
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithDeclarationPatternThatExcludesCancellation_ShouldStillReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is InvalidOperationException ioe)
        {
            Log(ioe);
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithDisjunctiveFilterThatExcludesCancellation_ShouldStillReportDiagnostic()
    {
        // Neither disjunct can match cancellation, so the filter rejects it and the
        // broad catch below still swallows it.
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is System.IO.IOException || ex is InvalidOperationException)
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithDisjunctiveFilterThatCanCatchCancellation_ShouldNotReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is System.IO.IOException || ex is OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }
}";

        await VerifyCS.VerifyAnalyzerAsync(test);
    }

    [Fact]
    public async Task EarlierCatchWithOrPatternFilterThatExcludesCancellation_ShouldStillReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException)
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithOrPatternFilterThatCanCatchCancellation_ShouldNotReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }
}";

        await VerifyCS.VerifyAnalyzerAsync(test);
    }

    [Theory]
    [InlineData("ex is TaskCanceledException { }")]
    [InlineData("ex is not TaskCanceledException { }")]
    public async Task EarlierCatchWithRecursivePatternOnCancellationSubtype_ShouldStillReportDiagnostic(string filter)
    {
        // A plain OperationCanceledException is not a TaskCanceledException, so the subtype test
        // (even with a narrowing subpattern, even negated) cannot cover all cancellation and the
        // broad catch below still swallows it.
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (" + filter + @")
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithRecursivePatternThatExcludesCancellation_ShouldStillReportDiagnostic()
    {
        // `System.IO.IOException { HResult: 5 }` is a type test with a narrowing subpattern.
        // IOException cannot be cancellation, so the filter rejects it and the broad catch
        // below still swallows it.
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is System.IO.IOException { HResult: 5 })
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Theory]
    [InlineData("ex is System.IO.IOException and { HResult: 5 }")]
    [InlineData("ex is { HResult: 5 } and System.IO.IOException")]
    public async Task EarlierCatchWithAndPatternUnknownOperandAndExcludingType_ShouldStillReportDiagnostic(string filter)
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (" + filter + @")
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Theory]
    [InlineData("ex is not (OperationCanceledException or { HResult: 5 })")]
    [InlineData("ex is not ({ HResult: 5 } or OperationCanceledException)")]
    public async Task EarlierCatchWithOrPatternUnknownOperandAndIncludingType_ShouldStillReportDiagnostic(string filter)
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (" + filter + @")
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithRecursivePatternThatCanCatchCancellation_ShouldNotReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is OperationCanceledException { CancellationToken.IsCancellationRequested: true })
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }
}";

        await VerifyCS.VerifyAnalyzerAsync(test);
    }

    [Fact]
    public async Task EarlierCatchWithNullCheckFilter_ShouldStillReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex == null)
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithNotNullFilterThatRethrows_ShouldNotReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex != null)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }
}";

        await VerifyCS.VerifyAnalyzerAsync(test);
    }

    [Fact]
    public async Task EarlierCancellationCatchThatSwallows_ShouldStillReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (OperationCanceledException)
        {
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithNullPatternFilter_ShouldStillReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is null)
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }

    [Fact]
    public async Task EarlierCatchWithNegatedEmptyRecursivePattern_ShouldStillReportDiagnostic()
    {
        var test = Harness + @"
    public async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DoAsync(token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException { })
        {
            throw;
        }
        {|#0:catch|} (Exception ex)
        {
            Log(ex);
        }
    }
}";

        var expected = VerifyCS.Diagnostic("CC019").WithLocation(0);
        await VerifyCS.VerifyAnalyzerAsync(test, expected);
    }
}
