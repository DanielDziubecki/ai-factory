using System.Net;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

/// <summary>What a stage reads of the product itself, from main: its rules and the index of its knowledge base (ADR-145).</summary>
public sealed class ProductSourcesTests
{
    private sealed class Repo(params string[] files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath["/o/shop/main/".Length..];
            return Task.FromResult(files.Contains(path)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"text of {path}") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static async Task<IReadOnlyList<StageInput>> Guides(params string[] files)
    {
        using var http = new HttpClient(new Repo(files));
        return await new ProductSources(http).GuidesAsync(new ProductRegistration("shop", ["o/shop"]), CancellationToken.None);
    }

    [Fact]
    public async Task A_product_with_a_knowledge_base_gives_its_index_after_its_rules() =>
        Assert.Equal(
            [new StageInput("o/shop:AGENTS.md@main", "text of AGENTS.md"), new StageInput("o/shop:docs/features/README.md@main", "text of docs/features/README.md")],
            await Guides("AGENTS.md", "docs/features/README.md"));

    [Fact]
    public async Task A_product_without_one_gives_only_what_it_has()
    {
        Assert.Equal("o/shop:AGENTS.md@main", Assert.Single(await Guides("AGENTS.md")).Source);
        Assert.Empty(await Guides());
    }

    [Fact]
    public void The_prompts_and_the_new_product_template_name_the_path_the_code_reads()
    {
        var root = FactoryPaths.Discover(AppContext.BaseDirectory);
        var template = Path.Combine(root.Prompts, "..", "..", "templates", "product-repo");

        Assert.Contains(ProductSources.KnowledgePath, File.ReadAllText(Path.Combine(root.Prompts, "_common.md")), StringComparison.Ordinal);
        Assert.Contains(ProductSources.KnowledgePath, File.ReadAllText(Path.Combine(root.Prompts, "developer.md")), StringComparison.Ordinal);
        Assert.Contains(ProductSources.KnowledgePath, File.ReadAllText(Path.Combine(template, "AGENTS.md")), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(template, ProductSources.KnowledgePath)));
    }

    /// <summary>54 of 93 conflict rebuilds clashed only in docs (ADR-171): the developer and a new product get the same rules.</summary>
    [Fact]
    public void The_developer_and_the_new_product_template_keep_parallel_tickets_off_the_same_doc_line()
    {
        var root = FactoryPaths.Discover(AppContext.BaseDirectory);
        var template = Path.Combine(root.Prompts, "..", "..", "templates", "product-repo", ProductSources.KnowledgePath);

        foreach (var text in new[] { File.ReadAllText(Path.Combine(root.Prompts, "developer.md")), File.ReadAllText(template) })
        {
            Assert.Contains("Leave a line that is still true alone", text, StringComparison.Ordinal);
            Assert.Contains("on its own line", text, StringComparison.Ordinal);
            Assert.Contains("list that every ticket would extend", text, StringComparison.Ordinal);
        }

        Assert.Contains("## The product's docs (ADR-171)", File.ReadAllText(Path.Combine(root.Prompts, "_common.md")), StringComparison.Ordinal);
        Assert.Contains("ADR-171", File.ReadAllText(Path.Combine(root.Prompts, "spec-critic.md")), StringComparison.Ordinal);
    }
}
