using Brutal.VulkanApi;

namespace FallingStar.Rendering;

/// <summary>Colour blend state shared by the sheath and wake pipelines.</summary>
internal static class PlasmaBlendState
{
    /// <summary>
    /// Pure additive One/One on RGB; the alpha channel is never written. KSA's additive preset
    /// (<c>Presets.BlendAttachment.BlendColorAdditive</c>) uses <c>DstAlpha</c> as the destination factor, which would
    /// scale the scene behind the glow by whatever the alpha channel happens to hold (rendering.md R2).
    /// </summary>
    internal static VkPipelineColorBlendAttachmentState CreateAttachment() => new()
    {
        BlendEnable = true,
        SrcColorBlendFactor = VkBlendFactor.One,
        DstColorBlendFactor = VkBlendFactor.One,
        ColorBlendOp = VkBlendOp.Add,
        SrcAlphaBlendFactor = VkBlendFactor.Zero,
        DstAlphaBlendFactor = VkBlendFactor.One,
        AlphaBlendOp = VkBlendOp.Add,
        ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit | VkColorComponentFlags.BBit,
    };
}
