using System;
using System.Collections.Generic;

namespace Songify_Slim.Util.General;

/// <summary>
/// Remembers which message is being edited, so the parameter window can show what works in it.
/// It stays set when the text box loses focus, because opening the window takes the focus away.
/// </summary>
internal static class PlaceholderHelp
{
    public static event Action Changed;

    /// <summary>Name of the message for the user. Null when no message was selected.</summary>
    public static string MessageName { get; private set; }

    /// <summary>Placeholders that work in the message. Null shows all of them.</summary>
    public static IReadOnlyList<string> Supported { get; private set; }

    public static void SetMessage(string messageName, IReadOnlyList<string> supported)
    {
        MessageName = messageName;
        Supported = supported;
        Changed?.Invoke();
    }

    public static void ShowAll() => SetMessage(null, null);
}
