using System.Collections.Generic;

namespace Songify_Slim.Models.BotResponses;

/// <summary>A titled section of the Responses settings page.</summary>
public sealed record BotResponseGroup(string TitleResourceKey, IReadOnlyList<BotResponseItem> Items);
