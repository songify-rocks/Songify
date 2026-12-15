namespace Songify_Slim.Models.WebSocket
{
    /// <summary>Outcome of a <c>queue_add</c> command.</summary>
    /// <param name="Message">Reply for the WebSocket client.</param>
    /// <param name="Request">The queued song; null when the request failed.</param>
    /// <param name="SingleArtist">Main artist, for the {single_artist} placeholder.</param>
    public sealed record WebSocketRequestResult(bool Success, string Message, RequestObject Request, string SingleArtist)
    {
        public static WebSocketRequestResult Added(string message, RequestObject request, string singleArtist = null) =>
            new(true, message, request, singleArtist);

        public static WebSocketRequestResult Failed(string message) => new(false, message, null, null);
    }
}
