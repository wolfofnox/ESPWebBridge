using ESPWebBridge.Services.Options;
using System;
using System.Collections.Generic;

namespace ESPWebBridge.Services.WebPreview;

public sealed class RoutingOption : OptionGroup
{
    public RoutingOption(IReadOnlyList<string> destination_ids,
                        Action onDelete,
                        string defaultPathRegex = "",
                        int defaultDestinationIdIndex = 0)
        : this(
            new TextOption("Path pattern", defaultValue: defaultPathRegex),
            new ComboBoxOption("Method", ["any", "GET", "POST"]),
            new ComboBoxOption("Destination", destination_ids, defaultSelectionIndex:defaultDestinationIdIndex),
            new ToggleOption("Log Requests", defaultValue:true),
            new ButtonOption("Delete", onDelete))
    {}

    private RoutingOption(
        TextOption pathRegex, 
        ComboBoxOption method, 
        ComboBoxOption destination_id,
        ToggleOption logRequests,
        ButtonOption deleteButton)
        : base("Routing", [pathRegex, method, destination_id, logRequests, deleteButton])
    {
        PathRegex = pathRegex;
        Method = method;
        Destination = destination_id;
        LogRequests = logRequests;
        DeleteButton = deleteButton;
    }

    public TextOption PathRegex { get; }
    public ComboBoxOption Method { get; }
    public ComboBoxOption Destination { get; }
    public ToggleOption LogRequests { get; }
    public ButtonOption DeleteButton { get; }
}