// Copyright (c) Microsoft. All Rights Reserved. Licensed under the MIT license.
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.Tools.Analyzers;
using Microsoft.CodeAnalysis.Tools.Tests.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.Tools.Tests.Analyzers
{
    public class AnalyzerRunnerTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ChecksSharedProjectReferences(bool sharedReferenceIsLoaded)
        {
            using var workspace = new AdhocWorkspace();
            var solution = workspace.CurrentSolution;
            var corlib = typeof(object).Assembly.Location;
            var references = new[] {
                MetadataReference.CreateFromFile(corlib),
                MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(corlib)!, "mscorlib.dll"))
            };

            ProjectId AddProject(string name, bool loaded, params ProjectId[] dependencies)
            {
                var id = ProjectId.CreateNewId();
                solution = solution.AddProject(ProjectInfo.Create(id, VersionStamp.Create(), name, name,
                    LanguageNames.CSharp, compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                    metadataReferences: loaded ? references : references.Take(1),
                    projectReferences: dependencies.Select(dependency => new ProjectReference(dependency))));
                return id;
            }

            var shared = AddProject("Shared", sharedReferenceIsLoaded);
            var left = AddProject("Left", true, shared);
            var right = AddProject("Right", true, shared);
            var app = AddProject("App", true, left, right);
            const string file = "/App/Program.cs";
            solution = solution.AddDocument(DocumentId.CreateNewId(app), "Program.cs",
                SourceText.From("class Program { void M() { int unused; } }"), filePath: file);
            var result = new CodeAnalysisResult(ImmutableHashSet<string>.Empty, ImmutableHashSet<string>.Empty);
            var logger = new TestLogger();
            await new AnalyzerRunner().RunCodeAnalysisAsync(result, ImmutableArray<DiagnosticAnalyzer>.Empty,
                solution.GetProject(app)!, ImmutableHashSet.Create(file), DiagnosticSeverity.Warning,
                ImmutableHashSet.Create("CS0168"), logger, CancellationToken.None);

            if (sharedReferenceIsLoaded)
            {
                Assert.Equal("CS0168", Assert.Single(Assert.Single(result.Diagnostics).Value).Id);
                Assert.Empty(logger.GetLog());
            }
            else
            {
                Assert.Empty(result.Diagnostics);
                Assert.Contains("dotnet restore", logger.GetLog());
            }
        }
    }
}
