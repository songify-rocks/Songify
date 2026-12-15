namespace Songify_Slim.Models.WebSocket
{
    public class QueueAddData
    {
        public string Track { get; set; }
        public string Requester { get; set; } = DefaultRequester;

        /// <summary>Queue label for requests without a requester. Not a Twitch user, so never mentioned in chat.</summary>
        public const string DefaultRequester = "WebSocket";
    }
}