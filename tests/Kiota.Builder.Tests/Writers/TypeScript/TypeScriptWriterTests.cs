using System;
using System.IO;

using Kiota.Builder.Writers.TypeScript;

using Xunit;

namespace Kiota.Builder.Tests.Writers.TypeScript;

public class TypeScriptWriterTests
{
    [Fact]
    public void WritesLfLineEndings()
    {
        var writer = new TypeScriptWriter("./", "graph");
        using var output = new StringWriter { NewLine = "\r\n" };
        writer.SetTextWriter(output);
        writer.WriteLine("export {};");
        Assert.Equal("export {};\n", output.ToString());
    }

    [Fact]
    public void Instantiates()
    {
        var writer = new TypeScriptWriter("./", "graph");
        Assert.NotNull(writer);
        Assert.NotNull(writer.PathSegmenter);
        Assert.Throws<ArgumentNullException>(() => new TypeScriptWriter(null, "graph"));
        Assert.Throws<ArgumentNullException>(() => new TypeScriptWriter("./", null));
    }
}
