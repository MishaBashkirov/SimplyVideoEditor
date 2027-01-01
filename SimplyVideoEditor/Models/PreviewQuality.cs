namespace SimplyVideoEditor.Models;

/// <summary>Resolution cap used only for the interactive preview.</summary>
public enum PreviewQuality
{
    /// <summary>Maximum preview height 540 px (fastest decoding).</summary>
    MaxSpeed540,

    /// <summary>Maximum preview height 720 px (balanced, default).</summary>
    Balanced720,

    /// <summary>Full project resolution.</summary>
    Full1080
}

/// <summary>Display entry of the preview quality drop-down.</summary>
public sealed record PreviewQualityOption(string Label, PreviewQuality Value)
{
    public override string ToString() => Label;
}
