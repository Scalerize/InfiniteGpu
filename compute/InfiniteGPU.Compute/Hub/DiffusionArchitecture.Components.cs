namespace InfiniteGPU.Compute.Hub;

public static partial class DiffusionArchitecture
{
    internal static int VocabularyCount(string architecture) => architecture switch
    {
        Hunyuan => 2, Video => 0, _ => 1
    };

    public const string Wan = "wan";
    public const string CogVideo = "cogvideox";
    public const string Hunyuan = "hunyuan-video";
    public const string GlyphVideo = "hunyuan-video-15";
    public const string Sana = "sana-video";
    public const string Ltx = "ltx-video";
    public const string Packed = "minimax-h3-video";
    public const string Parallel = "pan2-video";
    public const string Stable = "stable-diffusion";
    public const string TemporalUnet = "temporal-unet";
    public const string Video = "stable-video-diffusion";

    public static bool SupportsAdapter(string architecture) =>
        architecture is Wan or Hunyuan or GlyphVideo or CogVideo or Ltx or Packed or Parallel or Sana;

    internal static string[] Components(string architecture) => architecture switch
    {
        Wan or CogVideo or Sana or Parallel or Packed => ["text_encoder", "transformer", "vae"],
        Ltx => ["text_encoder", "transformer", "vae", "connectors", "audio_vae"],
        Hunyuan or GlyphVideo => ["text_encoder", "text_encoder_2", "transformer", "vae"],
        Stable or TemporalUnet => ["text_encoder", "unet", "vae"],
        Video => ["image_encoder", "unet", "vae"],
        _ => throw new ArgumentOutOfRangeException(nameof(architecture))
    };

    internal static bool JointVideo(string architecture) =>
        architecture is CogVideo or Hunyuan or GlyphVideo or Sana or Parallel or Ltx or Packed;

    public static string DefaultTask(string architecture) => architecture switch
    {
        Wan or CogVideo or Hunyuan or GlyphVideo or Sana or Parallel or TemporalUnet or Ltx or Packed => "text-to-video",
        Stable => "text-to-image", Video => "image-to-video",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture))
    };
}
