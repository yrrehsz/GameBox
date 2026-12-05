using System;
using System.Collections.Generic;

namespace GameBox.Library
{
    /// <summary>
    /// Determines whether a pinned shelf tile launches the game's primary executable
    /// or its configured secondary/modded launcher.
    /// </summary>
    public enum ShelfLaunchTarget
    {
        Primary,
        Secondary
    }

    /// <summary>
    /// Represents a single game pinned to a floating shelf panel.
    /// </summary>
    public class ShelfPin
    {
        public string GameId { get; set; } = "";
        public ShelfLaunchTarget LaunchTarget { get; set; } = ShelfLaunchTarget.Primary;
    }

    /// <summary>
    /// Persisted configuration for a single floating side shelf.
    /// </summary>
    public class ShelfConfig
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Shelf";
        public List<ShelfPin> Pins { get; set; } = new();
    }
}
