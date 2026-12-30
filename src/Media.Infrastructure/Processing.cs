using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Media.Application;
using Media.Domain;

namespace Media.Infrastructure;

public sealed class ProcessingOptions
{
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
    public int MaxConcurrentJobs { get; set; } = 2;
    public int MaxConcurrentFfmpegProcesses { get; set; } = 2;
    public int TimeoutSeconds { get; set; } = 600;
    public int MaxImageWidth { get; set; } = 12000;
    public int MaxImageHeight { get; set; } = 12000;
    public long MaxImagePixels { get; set; } = 60_000_000;
    public List<VariantDefinitionOptions> Variants { get; set; } = [];
    public List<VideoPresetOptions> VideoPresets { get; set; } = [];
    public List<HlsRenditionOptions> HlsRenditions { get; set; } = [];
    public VideoQualityOptions Video { get; set; } = new();
    public AudioProcessingOptions Audio { get; set; } = new();
    public List<CropPresetOptions> CropPresets { get; set; } = [new() { Name = "square", Aspect = "1:1" }, new() { Name = "portrait", Aspect = "4:5" }, new() { Name = "story", Aspect = "9:16" }, new() { Name = "landscape", Aspect = "16:9" }];
}
public sealed class WatermarkOptions { public string Mode { get; set; } = "Off"; public Guid? ImageMediaId { get; set; } public string? ImagePath { get; set; } public string Position { get; set; } = "bottom-right"; public double Scale { get; set; } = 0.2; public double Opacity { get; set; } = 0.7; public int Margin { get; set; } = 16; }
public sealed class VariantDefinitionOptions { public string Name { get; set; } = "variant"; public int MaxWidth { get; set; } public int MaxHeight { get; set; } public string Format { get; set; } = "webp"; public int Quality { get; set; } = 80; }
public sealed class VideoPresetOptions { public string Name { get; set; } = "mp4"; public int MaxWidth { get; set; } public int MaxHeight { get; set; } public string Format { get; set; } = "mp4"; public string VideoCodec { get; set; } = "libx264"; public string AudioCodec { get; set; } = "aac"; public int Crf { get; set; } = 23; }
public sealed class VideoQualityOptions { public int TargetFps { get; set; } = 30; public double TargetLufs { get; set; } = -14; public int CoverCandidates { get; set; } = 12; public int HlsSegmentSeconds { get; set; } = 2; public int SeekThumbSeconds { get; set; } = 5; }
public sealed class CropPresetOptions { public string Name { get; set; } = "square"; public string Aspect { get; set; } = "1:1"; }
public sealed class HlsRenditionOptions { public string Name { get; set; } = "360p"; public int Height { get; set; } = 360; public int MaxWidth { get; set; } = 640; public int Crf { get; set; } = 26; }

public sealed class ProcessingOptionsValidator : IValidateOptions<ProcessingOptions>
{
    public ValidateOptionsResult Validate(string? name, ProcessingOptions options)
    {
        var errors = new List<string>();
        if (options.MaxConcurrentJobs < 1 || options.MaxConcurrentFfmpegProcesses < 1) errors.Add("Processing concurrency must be positive.");
        if (options.TimeoutSeconds < 1) errors.Add("Processing:TimeoutSeconds must be positive.");
        if (options.Variants.Count == 0) errors.Add("Processing:Variants must contain at least one definition.");
        if (options.Variants.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(x => x.Count() > 1)) errors.Add("Processing:Variants names must be unique.");
        foreach (var item in options.Variants) if (string.IsNullOrWhiteSpace(item.Name) || item.MaxWidth < 1 || item.MaxHeight < 1 || item.Quality is < 1 or > 100 || item.Format is not ("webp" or "jpeg" or "jpg" or "png")) errors.Add($"Processing:Variants contains an invalid definition: {item.Name}.");
        if (options.VideoPresets.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(x => x.Count() > 1)) errors.Add("Processing:VideoPresets names must be unique.");
        if (options.HlsRenditions.Count < 3 || options.HlsRenditions.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(x => x.Count() > 1)) errors.Add("Processing:HlsRenditions must contain at least three unique definitions.");
        foreach (var item in options.HlsRenditions) if (string.IsNullOrWhiteSpace(item.Name) || item.Height < 1 || item.MaxWidth < 1 || item.Crf is < 0 or > 51) errors.Add($"Processing:HlsRenditions contains an invalid definition: {item.Name}.");
        foreach (var crop in options.CropPresets) if (string.IsNullOrWhiteSpace(crop.Name) || !crop.Aspect.Contains(":")) errors.Add($"Processing:CropPresets contains an invalid definition: {crop.Name}.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

public sealed class VariantDefinitionCache(IMemoryCache cache, IOptions<ProcessingOptions> options)
{
    public IReadOnlyList<VariantDefinitionOptions> ImageVariants => cache.GetOrCreate("mabiz:image-variants", entry => { entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5); return (IReadOnlyList<VariantDefinitionOptions>)options.Value.Variants.ToList(); })!;
    public IReadOnlyList<VideoPresetOptions> VideoPresets => cache.GetOrCreate("mabiz:video-presets", entry => { entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5); return (IReadOnlyList<VideoPresetOptions>)options.Value.VideoPresets.ToList(); })!;
    public IReadOnlyList<HlsRenditionOptions> HlsRenditions => cache.GetOrCreate("mabiz:hls-renditions", entry => { entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5); return (IReadOnlyList<HlsRenditionOptions>)options.Value.HlsRenditions.ToList(); })!;
}

public sealed class MediaProcessor(IObjectStorage storage, IOptions<ProcessingOptions> options, IOptions<VideoPolicyOptions> videoPolicy, IOptions<ProcessingOptions> processingOptions, IOptions<AudioProcessingOptions> audioOptions, VariantDefinitionCache definitions, IServiceScopeFactory scopes, FfmpegConcurrencyGate gate, IOptions<WatermarkOptions> watermarkOptions) : IMediaProcessor
{
    private readonly SemaphoreSlim concurrency = gate.Semaphore;
    private readonly WatermarkOptions watermark = watermarkOptions.Value;
    public async Task<IReadOnlyList<MediaVariant>> ProcessAsync(MediaAsset asset, string sourceKey, CancellationToken ct)
    {
        await concurrency.WaitAsync(ct);
        try { await using var source = await storage.OpenReadAsync(sourceKey, ct); return asset.MediaType == MediaType.Image ? await ProcessImageAsync(asset, source, ct) : asset.MediaType == MediaType.Audio ? await ProcessAudioAsync(asset, source, ct) : asset.MediaType == MediaType.Document ? await ProcessDocumentAsync(asset, source, ct) : await ProcessVideoAsync(asset, source, ct); }
        finally { concurrency.Release(); }
    }

    private async Task<IReadOnlyList<MediaVariant>> ProcessImageAsync(MediaAsset asset, Stream source, CancellationToken ct)
    {
        using var encodedSource = new MemoryStream(); await source.CopyToAsync(encodedSource, ct); var encodedBytes = encodedSource.ToArray();
        if (asset.DetectedMimeType == "image/avif") encodedBytes = await DecodeAvifAsync(encodedBytes, ct);
        using var data = SKData.CreateCopy(encodedBytes); using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid image data.");
        var info = codec.Info;
        if (info.Width > options.Value.MaxImageWidth || info.Height > options.Value.MaxImageHeight || (long)info.Width * info.Height > options.Value.MaxImagePixels) throw new InvalidDataException("Image dimensions exceed configured safety limits.");
        using var decoded = SKBitmap.Decode(data) ?? throw new InvalidDataException("Image decode failed.");
        using var bitmap = ApplyOrientation(decoded, ReadEncodedOrigin(data));
        asset.Width = bitmap.Width; asset.Height = bitmap.Height; asset.ImageFormat = asset.DetectedMimeType.Split('/')[1]; asset.PerceptualHash = ComputeDHash(bitmap);
        asset.Placeholder = BlurHashEncoder.Encode(bitmap); asset.DominantColor = DominantColor(bitmap);
        var result = new List<MediaVariant>();
        foreach (var definition in definitions.ImageVariants)
        {
            var scale = Math.Min(1d, Math.Min(definition.MaxWidth / (double)bitmap.Width, definition.MaxHeight / (double)bitmap.Height)); var width = Math.Max(1, (int)(bitmap.Width * scale)); var height = Math.Max(1, (int)(bitmap.Height * scale));
            using var resized = bitmap.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear)); using var image = SKImage.FromBitmap(resized); using var bytes = image.Encode(SKEncodedImageFormat.Webp, definition.Quality);
            var key = $"variants/{asset.Id:N}/{definition.Name}.webp"; await using var output = bytes.AsStream(); await storage.PutAsync(key, output, "image/webp", ct);
            result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = definition.Name, ContentType = "image/webp", Size = bytes.Size, Width = width, Height = height, StorageKey = key });
        }
        var crops = await RunStageAsync(asset.Id, "crop-presets", () => GenerateCropVariantsAsync(asset, bitmap, ct), ct);
        AddUniqueVariants(result, crops);
        var watermarked = await RunStageAsync(asset.Id, "watermark", () => ApplyImageWatermarkAsync(asset, result, ct), ct);
        AddUniqueVariants(result, watermarked);
        AddUniqueVariants(result, new[] { Original(asset) }); return result;
    }

    private async Task<IReadOnlyList<MediaVariant>> GenerateCropVariantsAsync(MediaAsset asset, SKBitmap source, CancellationToken ct)
    {
        var result = new List<MediaVariant>();
        foreach (var preset in options.Value.CropPresets)
        {
            var parts = preset.Aspect.Split(':');
            if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var aw) || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var ah) || aw <= 0 || ah <= 0) continue;
            var target = aw / ah; var sourceRatio = source.Width / (double)source.Height;
            var cropW = sourceRatio > target ? (int)Math.Round(source.Height * target) : source.Width;
            var cropH = sourceRatio > target ? source.Height : (int)Math.Round(source.Width / target);
            var focalX = Math.Clamp(asset.FocalX ?? 0.5, 0, 1); var focalY = Math.Clamp(asset.FocalY ?? 0.5, 0, 1);
            var left = Math.Clamp((int)Math.Round(focalX * source.Width - cropW / 2d), 0, source.Width - cropW);
            var top = Math.Clamp((int)Math.Round(focalY * source.Height - cropH / 2d), 0, source.Height - cropH);
            using var cropped = new SKBitmap(new SKImageInfo(cropW, cropH));
            using (var canvas = new SKCanvas(cropped)) { canvas.DrawBitmap(source, new SKRect(left, top, left + cropW, top + cropH), new SKRect(0, 0, cropW, cropH)); canvas.Flush(); }
            using var image = SKImage.FromBitmap(cropped); using var encoded = image.Encode(SKEncodedImageFormat.Webp, 85);
            var key = $"variants/{asset.Id:N}/crop-{preset.Name}.webp"; await using var output = encoded.AsStream(); await storage.PutAsync(key, output, "image/webp", ct);
            result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = "crop-" + preset.Name, ContentType = "image/webp", Size = encoded.Size, Width = cropW, Height = cropH, StorageKey = key });
        }
        return result;
    }

    private async Task<IReadOnlyList<MediaVariant>> ApplyImageWatermarkAsync(MediaAsset asset, IReadOnlyList<MediaVariant> clean, CancellationToken ct)
    {
        if (!asset.ApplyWatermark || watermark.Mode.Equals("Off", StringComparison.OrdinalIgnoreCase) || asset.MediaType != MediaType.Image) return [];
        if (string.IsNullOrWhiteSpace(watermark.ImagePath) || !File.Exists(watermark.ImagePath)) return [];
        using var mark = SKBitmap.Decode(watermark.ImagePath); if (mark is null) return [];
        var result = new List<MediaVariant>();
        foreach (var variant in clean.Where(x => x.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && x.Name != "original"))
        {
            await using var input = await storage.OpenReadAsync(variant.StorageKey, ct); using var bitmap = SKBitmap.Decode(input); if (bitmap is null) continue;
            var width = Math.Max(1, (int)Math.Round(bitmap.Width * Math.Clamp(watermark.Scale, 0.01, 1))); var height = Math.Max(1, (int)Math.Round(mark.Height * width / (double)mark.Width));
            using var canvas = new SKCanvas(bitmap); using var resized = mark.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear));
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(watermark.Opacity, 0, 1) * 255)) };
            var x = watermark.Position.Contains("left", StringComparison.OrdinalIgnoreCase) ? watermark.Margin : bitmap.Width - width - watermark.Margin;
            var y = watermark.Position.Contains("top", StringComparison.OrdinalIgnoreCase) ? watermark.Margin : bitmap.Height - height - watermark.Margin;
            canvas.DrawBitmap(resized, new SKRect(Math.Max(0, x), Math.Max(0, y), Math.Min(bitmap.Width, x + width), Math.Min(bitmap.Height, y + height)), paint); canvas.Flush();
            using var image = SKImage.FromBitmap(bitmap); using var encoded = image.Encode(SKEncodedImageFormat.Webp, 85); await using var output = encoded.AsStream(); await storage.PutAsync(variant.StorageKey, output, "image/webp", ct);
            result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = variant.Name, ContentType = "image/webp", Size = encoded.Size, Width = bitmap.Width, Height = bitmap.Height, StorageKey = variant.StorageKey });
        }
        return result;
    }

    private async Task<byte[]> DecodeAvifAsync(byte[] bytes, CancellationToken ct)
    {
        var directory = Path.Combine(Path.GetTempPath(), "mabiz-avif-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var input = Path.Combine(directory, "source.avif"); var output = Path.Combine(directory, "decoded.png");
            await File.WriteAllBytesAsync(input, bytes, ct);
            await RunAsync(options.Value.FfmpegPath, ["-y", "-i", input, "-frames:v", "1", "-map_metadata", "-1", output], directory, ct);
            return await File.ReadAllBytesAsync(output, ct);
        }
        finally { try { Directory.Delete(directory, true); } catch { } }
    }


    private async Task<IReadOnlyList<MediaVariant>> ProcessAudioAsync(MediaAsset asset, Stream source, CancellationToken ct)
    {
        var dir=Path.Combine(Path.GetTempPath(), "mabiz-audio", asset.Id.ToString("N")); Directory.CreateDirectory(dir); try { var input=Path.Combine(dir,"input"+asset.Extension); await using(var f=File.Create(input)) await source.CopyToAsync(f,ct); using var probe=JsonDocument.Parse(await RunAsync(options.Value.FfprobePath,["-v","error","-show_entries","format=duration","-of","json",input],dir,ct)); var d=probe.RootElement.GetProperty("format").GetProperty("duration").GetString(); if(!double.TryParse(d,NumberStyles.Float,CultureInfo.InvariantCulture,out var duration)||duration<=0||duration>audioOptions.Value.MaxDurationSeconds) throw new MediaValidationException("audio_too_long"); asset.DurationSeconds=duration; var m4a=Path.Combine(dir,"audio.m4a"); await RunAsync(options.Value.FfmpegPath,["-y","-i",input,"-c:a","aac","-b:a",audioOptions.Value.Bitrate,"-af",$"loudnorm=I={audioOptions.Value.LoudnessLufs.ToString(CultureInfo.InvariantCulture)}:LRA=7:TP=-2","-movflags","+faststart",m4a],dir,ct); asset.AudioLoudnessDb=audioOptions.Value.LoudnessLufs; var key=$"variants/{asset.Id:N}/audio.m4a"; await using(var f=File.OpenRead(m4a)) await storage.PutAsync(key,f,"audio/mp4",ct); var waveform=Path.Combine(dir,"waveform.json"); await RunAsync(options.Value.FfmpegPath,["-y","-i",input,"-ac","1","-ar","8000","-f","s16le","-acodec","pcm_s16le",Path.Combine(dir,"raw.pcm")],dir,ct); var raw=await File.ReadAllBytesAsync(Path.Combine(dir,"raw.pcm"),ct); var peaks=new double[Math.Clamp(audioOptions.Value.WaveformPoints,1,1000)]; for(var i=0;i<peaks.Length;i++){var start=(int)((long)i*raw.Length/peaks.Length);var end=(int)((long)(i+1)*raw.Length/peaks.Length);double max=0;for(var j=start;j+1<end;j+=2)max=Math.Max(max,Math.Abs(BitConverter.ToInt16(raw,j)/32768d));peaks[i]=Math.Round(max,4);}await File.WriteAllTextAsync(waveform,JsonSerializer.Serialize(peaks),ct);var waveKey=$"variants/{asset.Id:N}/waveform.json";await using(var f=File.OpenRead(waveform))await storage.PutAsync(waveKey,f,"application/json",ct);return [Original(asset),new MediaVariant{MediaAssetId=asset.Id,Name="audio",ContentType="audio/mp4",Size=new FileInfo(m4a).Length,StorageKey=key},new MediaVariant{MediaAssetId=asset.Id,Name="waveform",ContentType="application/json",Size=new FileInfo(waveform).Length,StorageKey=waveKey}]; } finally { try{Directory.Delete(dir,true);}catch{} }
    }
    private async Task<IReadOnlyList<MediaVariant>> ProcessDocumentAsync(MediaAsset asset, Stream source, CancellationToken ct)
    { var result=new List<MediaVariant>{Original(asset)}; if(asset.DetectedMimeType=="application/pdf"&&await ToolExistsAsync("pdftoppm")){var dir=Path.Combine(Path.GetTempPath(),"mabiz-doc",asset.Id.ToString("N"));Directory.CreateDirectory(dir);try{var input=Path.Combine(dir,"input.pdf");await using(var f=File.Create(input))await source.CopyToAsync(f,ct);var outBase=Path.Combine(dir,"page");try{await RunAsync("pdftoppm",["-f","1","-singlefile","-jpeg",input,outBase],dir,ct);}catch{}var jpg=outBase+".jpg";if(File.Exists(jpg)){var key=$"variants/{asset.Id:N}/document-thumbnail.jpg";await using var f=File.OpenRead(jpg);await storage.PutAsync(key,f,"image/jpeg",ct);result.Add(new MediaVariant{MediaAssetId=asset.Id,Name="document-thumbnail",ContentType="image/jpeg",Size=new FileInfo(jpg).Length,StorageKey=key});}}finally{try{Directory.Delete(dir,true);}catch{}}}return result; }
    private static Task<bool> ToolExistsAsync(string name)
{
    var fileName = OperatingSystem.IsWindows() ? name + ".exe" : name;
    var folders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
    return Task.FromResult(folders.Any(folder => File.Exists(Path.Combine(folder.Trim('"'), fileName))));
}
    private async Task<IReadOnlyList<MediaVariant>> ProcessVideoAsync(MediaAsset asset, Stream source, CancellationToken ct)
    {
        var directory = Path.Combine(Path.GetTempPath(), "mabiz-media", asset.Id.ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            var input = Path.Combine(directory, "input" + asset.Extension); await using (var file = File.Create(input)) await source.CopyToAsync(file, ct);
            var probe = await RunAsync(options.Value.FfprobePath, ["-v", "error", "-show_entries", "format=duration:stream=codec_type,width,height,codec_name,color_transfer,color_primaries,color_space", "-of", "json", input], directory, ct); using var document = JsonDocument.Parse(probe); var root = document.RootElement;
            if (root.TryGetProperty("format", out var format) && format.TryGetProperty("duration", out var duration) && double.TryParse(duration.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)) asset.DurationSeconds = seconds;
            if (root.TryGetProperty("streams", out var streams)) foreach (var streamInfo in streams.EnumerateArray())
            {
                if (streamInfo.TryGetProperty("codec_type", out var type) && type.GetString() == "audio") asset.HasAudio = true;
                if (streamInfo.TryGetProperty("codec_type", out var videoType) && videoType.GetString() == "video") { if (streamInfo.TryGetProperty("width", out var width)) asset.Width = width.GetInt32(); if (streamInfo.TryGetProperty("height", out var height)) asset.Height = height.GetInt32(); if (streamInfo.TryGetProperty("codec_name", out var codec)) asset.VideoCodec = codec.GetString(); }
            }
            asset.AspectRatio = asset.Width is > 0 && asset.Height is > 0 ? (asset.Width.Value / (double)asset.Height.Value).ToString("0.###", CultureInfo.InvariantCulture) : asset.AspectRatio;
            if (asset.HasAudio) asset.AudioLoudnessDb = processingOptions.Value.Video.TargetLufs;
            var policy = videoPolicy.Value;
            if (asset.DurationSeconds is null || asset.DurationSeconds <= 0 || asset.DurationSeconds > policy.MaxDurationSeconds) throw new MediaValidationException("video_too_long");
            if (asset.Width is null || asset.Height is null || Math.Max(asset.Width.Value, asset.Height.Value) > Math.Max(policy.MaxWidth, policy.MaxHeight) || Math.Min(asset.Width.Value, asset.Height.Value) > Math.Min(policy.MaxWidth, policy.MaxHeight)) throw new MediaValidationException("video_resolution_too_large");
            if (policy.AllowedAspectRatios.Count > 0 && !policy.AllowedAspectRatios.Any(x => Math.Abs(ParseRatio(x) - ParseRatio(asset.AspectRatio ?? "0")) < 0.01)) throw new MediaValidationException("video_aspect_not_allowed");
            var result = new List<MediaVariant>();
            var hdr = root.TryGetProperty("streams", out var probeStreams) && probeStreams.EnumerateArray().Any(x => x.TryGetProperty("color_transfer", out var transfer) && (transfer.GetString()?.Equals("smpte2084", StringComparison.OrdinalIgnoreCase) == true || transfer.GetString()?.Equals("arib-std-b67", StringComparison.OrdinalIgnoreCase) == true));
            var filterList = await RunAsync(options.Value.FfmpegPath, ["-hide_banner", "-filters"], directory, ct);
            var toneMapAvailable = filterList.Contains("zscale", StringComparison.OrdinalIgnoreCase) && filterList.Contains("tonemap", StringComparison.OrdinalIgnoreCase);
            var toneMap = hdr && toneMapAvailable ? "zscale=transfer=linear,tonemap=hable,zscale=transfer=bt709:primaries=bt709:matrix=bt709" : null;
            var transcodes = await RunStageAsync(asset.Id, "video-quality", () => Task.FromResult<IReadOnlyList<MediaVariant>>([]), ct);
            transcodes = await RunStageAsync(asset.Id, "transcode-ladder", () => GenerateTranscodesAsync(asset, input, directory, toneMap, ct), ct);
            result.AddRange(transcodes);
            if (transcodes.FirstOrDefault(x => x.Name == "mp4") is { Width: not null, Height: not null } fallback) { asset.Width = fallback.Width; asset.Height = fallback.Height; asset.AspectRatio = (asset.Width.Value / (double)asset.Height.Value).ToString("0.###", CultureInfo.InvariantCulture); }
            var hls = await RunStageAsync(asset.Id, "hls", () => GenerateHlsAsync(asset, input, directory, toneMap, ct), ct);
            result.AddRange(hls);
            asset.HlsMasterStorageKey = hls.FirstOrDefault(x => x.Name == "hls-master")?.StorageKey;
            if (ShouldApplyWatermark(asset))
            {
                var watermarkedVideo = await RunStageAsync(asset.Id, "watermark-video", () => GenerateVideoWatermarkAsync(asset, transcodes, input, directory, toneMap, ct), ct);
                result.AddRange(watermarkedVideo);
                var watermarkedHls = await RunStageAsync(asset.Id, "watermark-hls", () => GenerateHlsWatermarkAsync(asset, input, directory, toneMap, ct), ct);
                result.AddRange(watermarkedHls);
            }
            var posters = await RunStageAsync(asset.Id, "posters", () => GeneratePostersAsync(asset, input, directory, ct), ct);
            result.AddRange(posters);
            asset.PosterKeysJson = JsonSerializer.Serialize(posters.Select(x => x.Name)); asset.DefaultPosterStorageKey = posters.FirstOrDefault()?.StorageKey;
            var posterOne = posters.FirstOrDefault(x => x.Name == "poster-1");
            if (posterOne is not null)
            {
                await using var posterStream = await storage.OpenReadAsync(posterOne.StorageKey, ct); using var posterBitmap = SKBitmap.Decode(posterStream);
                if (posterBitmap is not null) { asset.Placeholder = BlurHashEncoder.Encode(posterBitmap); asset.DominantColor = DominantColor(posterBitmap); asset.PerceptualHash ??= ComputeDHash(posterBitmap); }
            }
            var previews = await RunStageAsync(asset.Id, "previews", () => GeneratePreviewsAsync(asset, input, directory, ct), ct); result.AddRange(previews);
            result.Add(Original(asset)); return result;
        }
        finally { try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch { } }
    }

    private async Task<IReadOnlyList<MediaVariant>> GenerateTranscodesAsync(MediaAsset asset, string input, string directory, string? toneMap, CancellationToken ct)
    {
        var result = new List<MediaVariant>();
        foreach (var preset in definitions.VideoPresets)
        {
            var extension = preset.Format is "jpeg" or "jpg" ? "jpg" : preset.Format; var output = Path.Combine(directory, preset.Name + "." + extension);
            if (preset.Format is "jpeg" or "jpg") await RunAsync(options.Value.FfmpegPath, ["-y", "-ss", "00:00:01", "-i", input, "-frames:v", "1", "-vf", $"scale='min({preset.MaxWidth},iw)':-2", output], directory, ct);
            else await RunAsync(options.Value.FfmpegPath, BuildTranscodeArgs(input, output, preset, toneMap), directory, ct);
            if (!File.Exists(output)) throw new InvalidOperationException("Media processing did not produce the configured variant.");
            if (preset.Format is not ("jpg" or "jpeg"))
            {
                using var outputProbe = JsonDocument.Parse(await RunAsync(options.Value.FfprobePath, ["-v", "error", "-show_entries", "stream=width,height", "-of", "json", output], directory, ct));
                var outputVideo = outputProbe.RootElement.GetProperty("streams").EnumerateArray().FirstOrDefault(x => x.TryGetProperty("width", out _) && x.TryGetProperty("height", out _));
                if (outputVideo.ValueKind != JsonValueKind.Undefined) { asset.Width = outputVideo.GetProperty("width").GetInt32(); asset.Height = outputVideo.GetProperty("height").GetInt32(); asset.AspectRatio = (asset.Width.Value / (double)asset.Height.Value).ToString("0.###", CultureInfo.InvariantCulture); }
            }
            var key = $"variants/{asset.Id:N}/{preset.Name}.{extension}"; await using var encoded = File.OpenRead(output); await storage.PutAsync(key, encoded, ContentTypeFor(extension), ct); result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = preset.Name, ContentType = ContentTypeFor(extension), Size = encoded.Length, Width = asset.Width, Height = asset.Height, StorageKey = key });
        }
        return result;
    }

    private bool ShouldApplyWatermark(MediaAsset asset) => asset.ApplyWatermark && !watermark.Mode.Equals("Off", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(watermark.ImagePath) && File.Exists(watermark.ImagePath);

    private async Task<IReadOnlyList<MediaVariant>> GenerateVideoWatermarkAsync(MediaAsset asset, IReadOnlyList<MediaVariant> clean, string input, string directory, string? toneMap, CancellationToken ct)
    {
        var source = clean.FirstOrDefault(x => x.Name == "mp4" && x.ContentType.Equals("video/mp4", StringComparison.OrdinalIgnoreCase));
        if (source is null) return [];
        var output = Path.Combine(directory, "watermarked-mp4.mp4");
        await RunAsync(options.Value.FfmpegPath, BuildWatermarkVideoArgs(input, output, toneMap), directory, ct);
        if (!File.Exists(output)) throw new InvalidOperationException("Video watermark processing did not produce an output.");
        var key = $"variants/{asset.Id:N}/watermarked-mp4.mp4";
        await using var content = File.OpenRead(output); await storage.PutAsync(key, content, "video/mp4", ct);
        return [new MediaVariant { MediaAssetId = asset.Id, Name = "watermarked-mp4", ContentType = "video/mp4", Size = new FileInfo(output).Length, Width = source.Width, Height = source.Height, StorageKey = key }];
    }

    private async Task<IReadOnlyList<MediaVariant>> GenerateHlsWatermarkAsync(MediaAsset asset, string input, string directory, string? toneMap, CancellationToken ct)
    {
        var result = new List<MediaVariant>();
        var root = Path.Combine(directory, "watermarked-hls"); Directory.CreateDirectory(root);
        var playlists = new List<(HlsRenditionOptions Definition, string Path)>();
        foreach (var rendition in definitions.HlsRenditions.OrderBy(x => x.Height))
        {
            var folder = Path.Combine(root, rendition.Name); Directory.CreateDirectory(folder);
            var playlist = Path.Combine(folder, "index.m3u8"); var segment = Path.Combine(folder, "segment-%05d.ts");
            await RunAsync(options.Value.FfmpegPath, BuildHlsArgs(input, playlist, segment, rendition, toneMap, true), directory, ct);
            playlists.Add((rendition, playlist));
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var key = $"watermarked-hls/{asset.Id:N}/{rendition.Name}/{Path.GetFileName(file)}";
                await using var content = File.OpenRead(file); await storage.PutAsync(key, content, Path.GetExtension(file).Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ? "application/vnd.apple.mpegurl" : "video/mp2t", ct);
            }
            var dimensions = BoundedDimensions(asset.Width ?? rendition.MaxWidth, asset.Height ?? rendition.Height, rendition.MaxWidth, rendition.Height);
            result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = "watermarked-hls-" + rendition.Name, ContentType = "application/vnd.apple.mpegurl", Size = new FileInfo(playlist).Length, Width = dimensions.Width, Height = dimensions.Height, StorageKey = $"watermarked-hls/{asset.Id:N}/{rendition.Name}/index.m3u8" });
        }
        var master = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
        foreach (var item in playlists) { var dimensions = BoundedDimensions(asset.Width ?? item.Definition.MaxWidth, asset.Height ?? item.Definition.Height, item.Definition.MaxWidth, item.Definition.Height); master.Append($"#EXT-X-STREAM-INF:BANDWIDTH={Math.Max(250000, item.Definition.Height * 1500)},RESOLUTION={dimensions.Width}x{dimensions.Height}\n{item.Definition.Name}/index.m3u8\n"); }
        var masterPath = Path.Combine(root, "master.m3u8"); await File.WriteAllTextAsync(masterPath, master.ToString(), ct);
        var masterKey = $"watermarked-hls/{asset.Id:N}/master.m3u8"; await using (var content = File.OpenRead(masterPath)) await storage.PutAsync(masterKey, content, "application/vnd.apple.mpegurl", ct);
        result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = "watermarked-hls-master", ContentType = "application/vnd.apple.mpegurl", Size = new FileInfo(masterPath).Length, Width = asset.Width, Height = asset.Height, StorageKey = masterKey });
        return result;
    }

    private async Task<IReadOnlyList<MediaVariant>> GenerateHlsAsync(MediaAsset asset, string input, string directory, string? toneMap, CancellationToken ct)
    {
        var result = new List<MediaVariant>();
        var root = Path.Combine(directory, "hls"); Directory.CreateDirectory(root);
        var playlistFiles = new List<(HlsRenditionOptions Definition, string Path)>();
        foreach (var rendition in definitions.HlsRenditions.OrderBy(x => x.Height))
        {
            var folder = Path.Combine(root, rendition.Name); Directory.CreateDirectory(folder); var playlist = Path.Combine(folder, "index.m3u8"); var segment = Path.Combine(folder, "segment-%05d.ts");
            await RunAsync(options.Value.FfmpegPath, BuildHlsArgs(input, playlist, segment, rendition, toneMap), directory, ct);
            playlistFiles.Add((rendition, playlist));
            foreach (var file in Directory.EnumerateFiles(folder)) { var key = $"hls/{asset.Id:N}/{rendition.Name}/{Path.GetFileName(file)}"; await using var content = File.OpenRead(file); await storage.PutAsync(key, content, Path.GetExtension(file).Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ? "application/vnd.apple.mpegurl" : "video/mp2t", ct); }
            var playlistSize = new FileInfo(playlist).Length; var dimensions = BoundedDimensions(asset.Width ?? rendition.MaxWidth, asset.Height ?? rendition.Height, rendition.MaxWidth, rendition.Height); result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = "hls-" + rendition.Name, ContentType = "application/vnd.apple.mpegurl", Size = playlistSize, Width = dimensions.Width, Height = dimensions.Height, StorageKey = $"hls/{asset.Id:N}/{rendition.Name}/index.m3u8" });
        }
        var master = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
        foreach (var item in playlistFiles) { var dimensions = BoundedDimensions(asset.Width ?? item.Definition.MaxWidth, asset.Height ?? item.Definition.Height, item.Definition.MaxWidth, item.Definition.Height); master.Append($"#EXT-X-STREAM-INF:BANDWIDTH={Math.Max(250000, item.Definition.Height * 1500)},RESOLUTION={dimensions.Width}x{dimensions.Height}\n{item.Definition.Name}/index.m3u8\n"); }
        var masterPath = Path.Combine(root, "master.m3u8"); await File.WriteAllTextAsync(masterPath, master.ToString(), ct); await using (var content = File.OpenRead(masterPath)) await storage.PutAsync($"hls/{asset.Id:N}/master.m3u8", content, "application/vnd.apple.mpegurl", ct);
        asset.HlsMasterStorageKey = $"hls/{asset.Id:N}/master.m3u8";
        result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = "hls-master", ContentType = "application/vnd.apple.mpegurl", Size = new FileInfo(masterPath).Length, Width = asset.Width, Height = asset.Height, StorageKey = asset.HlsMasterStorageKey });
        return result;
    }

    private async Task<IReadOnlyList<MediaVariant>> GeneratePostersAsync(MediaAsset asset, string input, string directory, CancellationToken ct)
    {
        var result=new List<MediaVariant>(); var duration=Math.Max(0,asset.DurationSeconds??0); var count=Math.Clamp(processingOptions.Value.Video.CoverCandidates,3,60); var candidates=new List<(double Time,string Path,double Score)>();
        for(var i=0;i<count;i++){var t=duration*i/count;var path=Path.Combine(directory,$"candidate-{i}.jpg");await RunAsync(options.Value.FfmpegPath,["-y","-ss",t.ToString(CultureInfo.InvariantCulture),"-i",input,"-frames:v","1","-vf","scale='min(640,iw)':-2",path],directory,ct);if(File.Exists(path))candidates.Add((t,path,PosterScore(path)));}
        var chosen=candidates.OrderByDescending(x=>x.Score).FirstOrDefault(); asset.ChosenCoverTimeSeconds=chosen.Path is null?null:chosen.Time; var times=new[]{chosen.Path is null?0:chosen.Time,duration*0.5,duration*0.9}; var names=new[]{"poster-1","poster-2","poster-3"};
        for(var i=0;i<names.Length;i++){var path=Path.Combine(directory,names[i]+".jpg");await RunAsync(options.Value.FfmpegPath,["-y","-ss",times[i].ToString(CultureInfo.InvariantCulture),"-i",input,"-frames:v","1","-vf","scale='min(1080,iw)':-2",path],directory,ct);if(!File.Exists(path))continue;var key=$"posters/{asset.Id:N}/{names[i]}.jpg";await using var content=File.OpenRead(path);await storage.PutAsync(key,content,"image/jpeg",ct);using var bmp=SKBitmap.Decode(path);result.Add(new MediaVariant{MediaAssetId=asset.Id,Name=names[i],ContentType="image/jpeg",Size=new FileInfo(path).Length,Width=bmp?.Width??asset.Width,Height=bmp?.Height??asset.Height,StorageKey=key});if(i==0&&bmp is not null){asset.Placeholder=BlurHashEncoder.Encode(bmp);asset.DominantColor=DominantColor(bmp);}}
        return result;
    }
    private double PosterScore(string path){using var bmp=SKBitmap.Decode(path);if(bmp is null)return 0;double sum=0,variance=0;var pixels=new List<double>();for(var y=0;y<bmp.Height;y+=Math.Max(1,bmp.Height/32))for(var x=0;x<bmp.Width;x+=Math.Max(1,bmp.Width/32)){var c=bmp.GetPixel(x,y);var l=(c.Red+c.Green+c.Blue)/3d;pixels.Add(l);sum+=l;}var avg=pixels.Count==0?0:sum/pixels.Count;foreach(var p in pixels)variance+=(p-avg)*(p-avg);variance=pixels.Count==0?0:variance/pixels.Count;var notBlack=avg>12?1d:0d;var brightness=1d-Math.Abs(avg-128)/128d;return variance*0.01+brightness*20+notBlack*20;}
    private async Task<IReadOnlyList<MediaVariant>> GeneratePreviewsAsync(MediaAsset asset, string input, string directory, CancellationToken ct)
    {
        var result = new List<MediaVariant>();
        var seconds = Math.Clamp(processingOptions.Value.Video.SeekThumbSeconds, 1, 60);
        var sprite = Path.Combine(directory, "thumbs.jpg");
        await RunAsync(options.Value.FfmpegPath, ["-y", "-i", input, "-vf", $"select='isnan(prev_selected_t)+gte(t-prev_selected_t,{seconds})',scale=160:-1,tile=10x10", "-frames:v", "1", sprite], directory, ct);
        if (File.Exists(sprite))
        {
            var key = $"previews/{asset.Id:N}/thumbs.jpg";
            await using (var f = File.OpenRead(sprite)) await storage.PutAsync(key, f, "image/jpeg", ct);
            var vtt = Path.Combine(directory, "thumbs.vtt");
            var cues = Math.Max(1, (int)Math.Ceiling((asset.DurationSeconds ?? 0) / seconds));
            var sb = new StringBuilder("WEBVTT\n\n");
            for (var i = 0; i < cues; i++)
            {
                var from = TimeSpan.FromSeconds(i * seconds);
                var to = TimeSpan.FromSeconds(Math.Min(asset.DurationSeconds ?? 0, (i + 1) * seconds));
                sb.Append(VttTime(from)).Append(" --> ").Append(VttTime(to)).Append("\nthumbs.jpg#xywh=").Append((i % 10) * 160).Append(',').Append((i / 10) * 90).Append(",160,90\n\n");
            }
            await File.WriteAllTextAsync(vtt, sb.ToString(), ct);
            var vk = $"previews/{asset.Id:N}/thumbs.vtt";
            await using (var vf = File.OpenRead(vtt)) await storage.PutAsync(vk, vf, "text/vtt", ct);
            result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = "seek-sprite", ContentType = "image/jpeg", Size = new FileInfo(sprite).Length, StorageKey = key });
            result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = "seek-vtt", ContentType = "text/vtt", Size = new FileInfo(vtt).Length, StorageKey = vk });
        }
        var hover = Path.Combine(directory, "hover.mp4");
        await RunAsync(options.Value.FfmpegPath, ["-y", "-i", input, "-t", "3", "-vf", "scale='min(480,iw)':-2", "-an", "-c:v", "libx264", "-movflags", "+faststart", hover], directory, ct);
        if (File.Exists(hover)) { var key = $"previews/{asset.Id:N}/hover.mp4"; await using var f = File.OpenRead(hover); await storage.PutAsync(key, f, "video/mp4", ct); result.Add(new MediaVariant { MediaAssetId = asset.Id, Name = "hover-preview", ContentType = "video/mp4", Size = new FileInfo(hover).Length, Width = 480, StorageKey = key }); }
        return result;
    }
    private static string VttTime(TimeSpan value) => $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}.{value.Milliseconds:000}";
    private IReadOnlyList<string> BuildTranscodeArgs(string input,string output,VideoPresetOptions preset,string? toneMap){var v=processingOptions.Value.Video;var vf=(toneMap is null?"":toneMap+",")+ $"scale=\'if(gt(iw,ih),min(iw,{preset.MaxWidth}),min(iw,{preset.MaxHeight}))\':\'if(gt(iw,ih),min(ih,{preset.MaxHeight}),min(ih,{preset.MaxWidth}))\':force_original_aspect_ratio=decrease:force_divisible_by=2,fps={Math.Clamp(v.TargetFps,1,120)},format=yuv420p";return ["-y","-i",input,"-vf",vf,"-fps_mode","cfr","-c:v",preset.VideoCodec,"-preset","medium","-crf",preset.Crf.ToString(CultureInfo.InvariantCulture),"-c:a",preset.AudioCodec,"-af",$"loudnorm=I={v.TargetLufs.ToString(CultureInfo.InvariantCulture)}:LRA=7:TP=-2","-movflags","+faststart","-colorspace","bt709","-color_primaries","bt709","-color_trc","bt709",output];}
    private IReadOnlyList<string> BuildWatermarkVideoArgs(string input,string output,string? toneMap){var v=processingOptions.Value.Video;var filter=BuildWatermarkFilter(toneMap, "scale=\'min(iw,1920)\':\'min(ih,1080)\':force_original_aspect_ratio=decrease");return ["-y","-i",input,"-i",watermark.ImagePath!,"-filter_complex",filter,"-fps_mode","cfr","-c:v","libx264","-preset","medium","-crf","23","-c:a","aac","-af",$"loudnorm=I={v.TargetLufs.ToString(CultureInfo.InvariantCulture)}:LRA=7:TP=-2","-movflags","+faststart",output];}
    private string BuildWatermarkFilter(string? toneMap, string scale){var positionX=watermark.Position.Contains("left",StringComparison.OrdinalIgnoreCase)?watermark.Margin.ToString(CultureInfo.InvariantCulture):$"main_w-overlay_w-{watermark.Margin}";var positionY=watermark.Position.Contains("top",StringComparison.OrdinalIgnoreCase)?watermark.Margin.ToString(CultureInfo.InvariantCulture):$"main_h-overlay_h-{watermark.Margin}";var alpha=Math.Clamp(watermark.Opacity,0,1).ToString(CultureInfo.InvariantCulture);var prefix=toneMap is null?"":toneMap+",";return $"[0:v]{prefix}{scale}[base];[1:v]format=rgba[wm0];[wm0][base]scale2ref=w=main_w*{Math.Clamp(watermark.Scale,0.01,1).ToString(CultureInfo.InvariantCulture)}:h=-1[wm][ref];[wm]colorchannelmixer=aa={alpha}[mark];[base][mark]overlay={positionX}:{positionY}:format=auto[v]";}
    private IReadOnlyList<string> BuildHlsArgs(string input,string playlist,string segment,HlsRenditionOptions r,string? toneMap,bool applyWatermark = false){var v=processingOptions.Value.Video;var vf=(toneMap is null?"":toneMap+",")+ $"scale=\'if(gt(iw,ih),min(iw,{r.MaxWidth}),min(iw,{r.Height}))\':\'if(gt(iw,ih),min(ih,{r.Height}),min(ih,{r.MaxWidth}))\':force_original_aspect_ratio=decrease,pad=ceil(iw/2)*2:ceil(ih/2)*2,fps={Math.Clamp(v.TargetFps,1,120)},format=yuv420p";if(applyWatermark)return ["-y","-i",input,"-i",watermark.ImagePath!,"-filter_complex",$"[0:v]{vf}[base];[1:v]format=rgba[wm0];[wm0][base]scale2ref=w=main_w*{Math.Clamp(watermark.Scale,0.01,1).ToString(CultureInfo.InvariantCulture)}:h=-1[wm][ref];[wm]colorchannelmixer=aa={Math.Clamp(watermark.Opacity,0,1).ToString(CultureInfo.InvariantCulture)}[mark];[base][mark]overlay={(watermark.Position.Contains("left",StringComparison.OrdinalIgnoreCase)?watermark.Margin.ToString(CultureInfo.InvariantCulture):$"main_w-overlay_w-{watermark.Margin}")}:{(watermark.Position.Contains("top",StringComparison.OrdinalIgnoreCase)?watermark.Margin.ToString(CultureInfo.InvariantCulture):$"main_h-overlay_h-{watermark.Margin}")}:format=auto[v]","-map","[v]","-map","0:a?","-fps_mode","cfr","-c:v","libx264","-preset","medium","-crf",r.Crf.ToString(CultureInfo.InvariantCulture),"-c:a","aac","-af",$"loudnorm=I={v.TargetLufs.ToString(CultureInfo.InvariantCulture)}:LRA=7:TP=-2","-f","hls","-hls_time",Math.Clamp(v.HlsSegmentSeconds,1,10).ToString(CultureInfo.InvariantCulture),"-hls_playlist_type","vod","-hls_flags","independent_segments","-force_key_frames","expr:gte(t,n_forced*2)","-hls_segment_filename",segment,playlist];return ["-y","-i",input,"-vf",vf,"-fps_mode","cfr","-c:v","libx264","-preset","medium","-crf",r.Crf.ToString(CultureInfo.InvariantCulture),"-c:a","aac","-af",$"loudnorm=I={v.TargetLufs.ToString(CultureInfo.InvariantCulture)}:LRA=7:TP=-2","-f","hls","-hls_time",Math.Clamp(v.HlsSegmentSeconds,1,10).ToString(CultureInfo.InvariantCulture),"-hls_playlist_type","vod","-hls_flags","independent_segments","-force_key_frames","expr:gte(t,n_forced*2)","-hls_segment_filename",segment,playlist];}

    private sealed record StageOutput(string Name, string ContentType, long Size, int? Width, int? Height, string StorageKey);

    private async Task<IReadOnlyList<MediaVariant>> RunStageAsync(Guid assetId, string stageName, Func<Task<IReadOnlyList<MediaVariant>>> generate, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await using var claimScope = scopes.CreateAsyncScope();
            var claimDb = claimScope.ServiceProvider.GetRequiredService<MediaDb>();
            await using var claim = await claimDb.Database.BeginTransactionAsync(ct);
            await claimDb.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"MediaProcessingSteps\" (\"Id\", \"MediaAssetId\", \"Step\", \"Status\", \"Attempts\") VALUES ({Guid.NewGuid()}, {assetId}, {stageName}, {(int)ProcessingStepStatus.Pending}, {0}) ON CONFLICT (\"MediaAssetId\", \"Step\") DO NOTHING", ct);
            var step = await claimDb.MediaProcessingSteps.FromSqlInterpolated($"SELECT * FROM \"MediaProcessingSteps\" WHERE \"MediaAssetId\" = {assetId} AND \"Step\" = {stageName} FOR UPDATE").SingleAsync(ct);
            if (step.Status == ProcessingStepStatus.Completed && !string.IsNullOrWhiteSpace(step.OutputsJson))
            {
                var saved = JsonSerializer.Deserialize<StageOutput[]>(step.OutputsJson) ?? [];
                if (saved.Length > 0 && await OutputsExistAsync(saved, ct))
                {
                    await claim.CommitAsync(ct);
                    return saved.Select(x => new MediaVariant { MediaAssetId = assetId, Name = x.Name, ContentType = x.ContentType, Size = x.Size, Width = x.Width, Height = x.Height, StorageKey = x.StorageKey }).ToList();
                }
                step.Status = ProcessingStepStatus.Pending; step.OutputsJson = null; step.CompletedAt = null;
            }
            if (step.Status == ProcessingStepStatus.Running && step.LockedUntil > DateTimeOffset.UtcNow)
            {
                await claim.CommitAsync(ct);
                await Task.Delay(75, ct);
                continue;
            }
            step.Status = ProcessingStepStatus.Running; step.Attempts++; step.StartedAt = DateTimeOffset.UtcNow; step.LockedUntil = DateTimeOffset.UtcNow.AddMinutes(15); step.LastError = null;
            await claimDb.SaveChangesAsync(ct); await claim.CommitAsync(ct);
            try
            {
                var generated = await generate();
                var output = JsonSerializer.Serialize(generated.Select(x => new StageOutput(x.Name, x.ContentType, x.Size, x.Width, x.Height, x.StorageKey)).ToArray());
                await using var saveScope = scopes.CreateAsyncScope();
                var saveDb = saveScope.ServiceProvider.GetRequiredService<MediaDb>();
                var savedStep = await saveDb.MediaProcessingSteps.SingleAsync(x => x.MediaAssetId == assetId && x.Step == stageName, ct);
                savedStep.OutputsJson = output; savedStep.Status = ProcessingStepStatus.Completed; savedStep.CompletedAt = DateTimeOffset.UtcNow; savedStep.LockedUntil = null; savedStep.LastError = null;
                await saveDb.SaveChangesAsync(ct);
                return generated;
            }
            catch (Exception ex)
            {
                await using var failScope = scopes.CreateAsyncScope();
                var failDb = failScope.ServiceProvider.GetRequiredService<MediaDb>();
                var failed = await failDb.MediaProcessingSteps.SingleAsync(x => x.MediaAssetId == assetId && x.Step == stageName, CancellationToken.None);
                failed.Status = ProcessingStepStatus.Pending; failed.LockedUntil = null; failed.LastError = ex.Message;
                await failDb.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }
    }

    private async Task<bool> OutputsExistAsync(IReadOnlyList<StageOutput> outputs, CancellationToken ct)
    {
        foreach (var output in outputs) if (!await storage.ExistsAsync(output.StorageKey, ct)) return false;
        return true;
    }

    private static string ComputeDHash(SKBitmap bitmap)
    {
        using var small = bitmap.Resize(new SKImageInfo(9, 8), new SKSamplingOptions(SKFilterMode.Linear)); ulong hash = 0;
        for (var y = 0; y < 8; y++) for (var x = 0; x < 8; x++) if (small.GetPixel(x, y).Red > small.GetPixel(x + 1, y).Red) hash |= 1UL << (y * 8 + x);
        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    private static MediaVariant Original(MediaAsset asset) => new() { MediaAssetId = asset.Id, Name = "original", ContentType = asset.DetectedMimeType, Size = asset.FileSize, Width = asset.Width, Height = asset.Height, StorageKey = asset.OriginalStorageKey };
    private static void AddUniqueVariants(List<MediaVariant> destination, IEnumerable<MediaVariant> additions)
    {
        var names = destination.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var variant in additions) if (names.Add(variant.Name)) destination.Add(variant);
    }
    private static SKBitmap ApplyOrientation(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.Default or SKEncodedOrigin.TopLeft) return source.Copy();
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var bitmap = new SKBitmap(swap ? source.Height : source.Width, swap ? source.Width : source.Height);
        using var canvas = new SKCanvas(bitmap);
        switch (origin)
        {
            case SKEncodedOrigin.RightTop:
                canvas.Translate(source.Height, 0); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, source.Width); canvas.RotateDegrees(-90); break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(source.Width, source.Height); canvas.RotateDegrees(180); break;
            case SKEncodedOrigin.TopRight:
                canvas.Translate(source.Width, 0); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, source.Height); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;
        }
        canvas.DrawBitmap(source, 0, 0);
        canvas.Flush();
        return bitmap;
    }
    private static SKEncodedOrigin ReadEncodedOrigin(SKData data)
    {
        var bytes = data.ToArray();
        for (var i = 2; i + 10 < bytes.Length;)
        {
            if (bytes[i] != 0xff) break;
            var marker = bytes[i + 1];
            if (marker == 0xda || marker == 0xd9) break;
            var length = (bytes[i + 2] << 8) | bytes[i + 3];
            if (length < 2 || i + 2 + length > bytes.Length) break;
            if (marker == 0xe1 && length >= 8 && Encoding.ASCII.GetString(bytes, i + 4, 6) == "Exif\0\0")
            {
                var tiff = i + 10; var little = bytes[tiff] == (byte)'I';
                if ((little ? bytes[tiff + 1] == (byte)'I' : bytes[tiff + 1] == (byte)'M') && Read16(bytes, tiff + 2, little) == 42)
                {
                    var ifd = tiff + (int)Read32(bytes, tiff + 4, little); if (ifd + 2 <= bytes.Length)
                    {
                        var count = Read16(bytes, ifd, little);
                        for (var n = 0; n < count; n++)
                        {
                            var entry = ifd + 2 + n * 12; if (entry + 12 > bytes.Length) break;
                            if (Read16(bytes, entry, little) == 0x0112) return Read16(bytes, entry + 8, little) switch { 2 => SKEncodedOrigin.TopRight, 3 => SKEncodedOrigin.BottomRight, 4 => SKEncodedOrigin.BottomLeft, 5 => SKEncodedOrigin.LeftTop, 6 => SKEncodedOrigin.RightTop, 7 => SKEncodedOrigin.RightBottom, 8 => SKEncodedOrigin.LeftBottom, _ => SKEncodedOrigin.TopLeft };
                        }
                    }
                }
            }
            i += 2 + length;
        }
        for (var marker = 0; marker + 10 < bytes.Length; marker++)
        {
            if (bytes[marker] != (byte)'E' || bytes[marker + 1] != (byte)'x' || bytes[marker + 2] != (byte)'i' || bytes[marker + 3] != (byte)'f') continue;
            var tiff = marker + 6; if (tiff + 8 > bytes.Length) continue;
            var little = bytes[tiff] == (byte)'I' && bytes[tiff + 1] == (byte)'I';
            var big = bytes[tiff] == (byte)'M' && bytes[tiff + 1] == (byte)'M'; if (!little && !big) continue;
            var ifd = tiff + (int)Read32(bytes, tiff + 4, little); if (ifd + 2 > bytes.Length) continue;
            for (var n = 0; n < Read16(bytes, ifd, little); n++)
            {
                var entry = ifd + 2 + n * 12; if (entry + 12 > bytes.Length) break;
                if (Read16(bytes, entry, little) == 0x0112) return Read16(bytes, entry + 8, little) switch { 2 => SKEncodedOrigin.TopRight, 3 => SKEncodedOrigin.BottomRight, 4 => SKEncodedOrigin.BottomLeft, 5 => SKEncodedOrigin.LeftTop, 6 => SKEncodedOrigin.RightTop, 7 => SKEncodedOrigin.RightBottom, 8 => SKEncodedOrigin.LeftBottom, _ => SKEncodedOrigin.TopLeft };
            }
        }
        return SKEncodedOrigin.TopLeft;
    }
    private static int Read16(byte[] bytes, int offset, bool little) => little ? bytes[offset] | bytes[offset + 1] << 8 : bytes[offset] << 8 | bytes[offset + 1];
    private static double ParseRatio(string value) { var parts = value.Split(':'); return parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && b != 0 ? a / b : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio) ? ratio : 0; }
    private static uint Read32(byte[] bytes, int offset, bool little) => little ? (uint)(bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16 | bytes[offset + 3] << 24) : (uint)(bytes[offset] << 24 | bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3]);
    private static (int Width, int Height) BoundedDimensions(int width, int height, int maxWidth, int maxHeight)
    {
                if (height > width) (maxWidth, maxHeight) = (maxHeight, maxWidth);
        var scale = Math.Min(1d, Math.Min(maxWidth / (double)Math.Max(1, width), maxHeight / (double)Math.Max(1, height)));
        return (Math.Max(2, (int)Math.Ceiling(width * scale / 2) * 2), Math.Max(2, (int)Math.Ceiling(height * scale / 2) * 2));
    }
    private static string ContentTypeFor(string extension) => extension switch { "jpg" or "jpeg" => "image/jpeg", "png" => "image/png", "webp" => "image/webp", "mp4" => "video/mp4", "m3u8" => "application/vnd.apple.mpegurl", _ => "application/octet-stream" };
    private static string DominantColor(SKBitmap bitmap)
    {
        long r = 0, g = 0, b = 0, count = 0;
        for (var y = 0; y < bitmap.Height; y += Math.Max(1, bitmap.Height / 32)) for (var x = 0; x < bitmap.Width; x += Math.Max(1, bitmap.Width / 32)) { var color = bitmap.GetPixel(x, y); r += color.Red; g += color.Green; b += color.Blue; count++; }
        return count == 0 ? "#000000" : $"#{r / count:x2}{g / count:x2}{b / count:x2}";
    }
    private async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct); linked.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds)); using var process = new Process { StartInfo = new ProcessStartInfo { FileName = executable, WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } }; foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument); process.Start(); var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(linked.Token); } catch (OperationCanceledException) { try { if (!process.HasExited) process.Kill(true); } catch { } try { await process.WaitForExitAsync(CancellationToken.None); } catch { } if (ct.IsCancellationRequested) throw; throw new TimeoutException("Media processing timed out."); } var output = await stdout; var error = await stderr; if (process.ExitCode != 0) throw new InvalidOperationException($"Media processing failed: {error}"); return output;
    }
}
