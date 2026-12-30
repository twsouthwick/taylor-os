using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class TestConventionTests
{
    private const int PostgresMethodCeiling = 197;

    [Fact]
    public void TestFilesDoNotAddMethodsWithoutArrangeActAssert()
    {
        // Arrange
        var root = FindTestsDirectory();
        var allowed = File.ReadLines(Path.Combine(root, "TestStructureAllowlist.txt"))
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal);

        // Act
        var violations = ReadTestMethods(root)
            .Where(test => !allowed.Contains(test.Path) && !HasSectionComments(test.Method))
            .Select(test => $"{test.Path}:{test.Method.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {test.Method.Identifier.ValueText}")
            .ToArray();

        // Assert
        Assert.True(violations.Length == 0,
            "Add // Arrange, // Act and // Assert (or // Act & Assert for a one-line throw check):\n"
            + string.Join('\n', violations));
    }

    [Fact]
    public void PostgresTestsDoNotExceedTheRecordedMethodCeiling()
    {
        // Arrange
        var root = FindTestsDirectory();

        // Act
        var count = ReadTestMethods(root).Count(test => test.IsPostgres);

        // Assert
        Assert.InRange(count, 0, PostgresMethodCeiling);
    }

    private static bool HasSectionComments(MethodDeclarationSyntax method)
    {
        if (method.Body is not { } body)
            return false;

        var sections = body.Statements.SelectMany(statement => statement.GetLeadingTrivia())
            .Where(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia))
            .Select(trivia => trivia.ToString().TrimEnd())
            .Where(comment => comment is "// Arrange" or "// Act" or "// Assert" or "// Act & Assert")
            .ToArray();

        return sections is ["// Arrange", "// Act", "// Assert"] or ["// Arrange", "// Act & Assert"];
    }

    private static IEnumerable<(string Path, MethodDeclarationSyntax Method, bool IsPostgres)> ReadTestMethods(string root)
    {
        foreach (var file in SourceFiles(root).Order(StringComparer.Ordinal))
        {
            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            var syntax = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            foreach (var method in syntax.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var attributes = method.AttributeLists.SelectMany(list => list.Attributes).Select(AttributeName).ToArray();
                var isPostgres = attributes.Any(name => name is "PostgresFact" or "PostgresTheory");
                if (isPostgres || attributes.Any(name => name is "Fact" or "Theory" or "BrowserTheory" or "CopilotLiveFact"))
                    yield return (path, method, isPostgres);
            }
        }
    }

    private static string AttributeName(AttributeSyntax attribute)
    {
        var name = attribute.Name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => throw new InvalidOperationException($"Unrecognized attribute name: {attribute.Name}")
        };
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;
    }

    private static IEnumerable<string> SourceFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.cs")
            .Concat(Directory.EnumerateDirectories(directory)
                .Where(path => Path.GetFileName(path) is not ("bin" or "obj"))
                .SelectMany(SourceFiles));

    private static string FindTestsDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "taylor-os.slnx")))
                return Path.Combine(directory.FullName, "tests");
        }

        throw new InvalidOperationException("The Taylor OS source checkout could not be found.");
    }
}
