using System.Reflection;
using Xunit;

namespace MoDi.Desktop.Tests.Composition;

public sealed class ApplicationBrandMetadataTests
{
    [Fact]
    public void Visible_product_and_file_title_use_brand_but_assembly_identity_is_preserved()
    {
        var app = typeof(App).Assembly;
        Assert.Equal("MoDi.Desktop", app.GetName().Name);
        Assert.Equal("墨堤", app.GetCustomAttribute<AssemblyProductAttribute>()!.Product);
        Assert.Equal("墨堤", app.GetCustomAttribute<AssemblyTitleAttribute>()!.Title);
    }
}
