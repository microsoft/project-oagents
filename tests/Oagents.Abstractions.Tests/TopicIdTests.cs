namespace Oagents.Abstractions.Tests;

public sealed class TopicIdTests
{
    [Theory]
    [InlineData("com.contoso.marketing.campaign.requested.v1")]
    [InlineData("com.contoso.marketing.social-post.drafted.v1")]
    [InlineData("io.oagents.budget.exhausted.v1")]
    [InlineData("com.contoso.claims.submitted.v12")]
    [InlineData("com.contoso.drafted.v1")]
    public void AnEventTypeNameIsAnOrganizationANameAndAMajorVersion(string name)
    {
        Assert.True(EventTypeName.IsValid(name));
        Assert.Equal(name, new TopicId(name, "campaign-1").Type);
    }

    [Theory]
    [InlineData("com.contoso.marketing.article.drafted")]
    [InlineData("contoso.drafted.v1")]
    [InlineData("com.contoso.marketing.Article.drafted.v1")]
    [InlineData("com.contoso.marketing.article.drafted.V1")]
    [InlineData("com.contoso.marketing.article.drafted.v0")]
    [InlineData("com.contoso.marketing.article.drafted.v01")]
    [InlineData("com.contoso.marketing.article_drafted.v1")]
    [InlineData("com..contoso.drafted.v1")]
    [InlineData("com.contoso.-drafted.v1")]
    [InlineData("com.contoso.drafted-.v1")]
    [InlineData("com.contoso.marketing.article.drafted.v1.")]
    [InlineData("Microsoft.Storage.BlobCreated")]
    [InlineData("com.contoso.drafted.v1\n")]
    [InlineData("")]
    public void ANameThatBreaksTheConventionIsRejected(string name)
    {
        Assert.False(EventTypeName.IsValid(name));
        Assert.False(EventTypeName.TryParse(name, out _, out _));
        var error = Assert.Throws<ArgumentException>(() => new TopicId(name, "campaign-1"));
        Assert.Contains("event type name", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANameIsAtMostMaxLengthCharacters()
    {
        var name = $"com.contoso.{new string('a', EventTypeName.MaxLength - "com.contoso..v1".Length)}.v1";
        Assert.Equal(EventTypeName.MaxLength, name.Length);
        Assert.True(EventTypeName.IsValid(name));
        Assert.False(EventTypeName.IsValid("x" + name));
    }

    [Fact]
    public void ANameSplitsIntoItsBaseNameAndMajorVersion()
    {
        Assert.True(EventTypeName.TryParse("com.contoso.marketing.article.drafted.v2", out var baseName, out var version));
        Assert.Equal(("com.contoso.marketing.article.drafted", 2), (baseName, version));
        Assert.True(EventTypeName.TryParse("io.oagents.v2.migrated.v999999999", out baseName, out version));
        Assert.Equal(("io.oagents.v2.migrated", 999_999_999), (baseName, version));
        Assert.False(EventTypeName.TryParse("com.contoso.drafted", out _, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("line\nbreak")]
    public void ASourceIsAKey(string source)
    {
        Assert.False(TopicId.IsValidSource(source));
        Assert.Throws<ArgumentException>(() => new TopicId(Events.Drafted, source));
    }

    [Fact]
    public void TheStringFormSplitsAtTheFirstSlash()
    {
        var topic = TopicId.Parse("com.contoso.marketing.article.drafted.v1/tenant-a/campaign-1");
        Assert.Equal(new TopicId(Events.Drafted, "tenant-a/campaign-1"), topic);
        Assert.Equal("com.contoso.marketing.article.drafted.v1/tenant-a/campaign-1", topic.ToString());
        Assert.NotEqual(new TopicId(Events.Drafted, "Campaign-1"), new TopicId(Events.Drafted, "campaign-1"));

        foreach (var invalid in new[] { Events.Drafted, "/campaign-1", Events.Drafted + "/", "Microsoft.Storage.BlobCreated/x" })
        {
            Assert.False(TopicId.TryParse(invalid, out _));
            Assert.Throws<FormatException>(() => TopicId.Parse(invalid));
        }
    }
}
