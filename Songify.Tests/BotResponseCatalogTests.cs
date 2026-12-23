using System.Globalization;
using System.Linq;
using Songify_Slim.Models.BotResponses;
using Songify_Slim.Properties;
using Xunit;

namespace Songify.Tests;

public class BotResponseCatalogTests
{
    [Fact]
    public void Every_response_is_listed_once()
    {
        Assert.Equal(17, BotResponseCatalog.All.Count);
        Assert.Equal(BotResponseCatalog.All.Count, BotResponseCatalog.All.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public void Groups_and_responses_have_a_title()
    {
        foreach (string key in BotResponseCatalog.Groups.Select(g => g.TitleResourceKey)
                     .Concat(BotResponseCatalog.All.Select(r => r.TitleResourceKey)))
            Assert.False(string.IsNullOrEmpty(Resources.ResourceManager.GetString(key, CultureInfo.InvariantCulture)), key);
    }
}
