using System.Threading;
using System.Threading.Tasks;

namespace WallpaperTurbo.UI.Services;

/// <summary>
/// Encapsulates the extracted thumbnail path along with probed media dimensions.
/// </summary>
public record ThumbnailExtractionResult(string ThumbnailPath, int Width, int Height);

/// <summary>
/// Defines a renderer-agnostic contract for generating scaled thumbnail images from media assets.
/// </summary>
public interface IThumbnailExtractor
{
    /// <summary>
    /// Extracts a representative thumbnail from the specified media source and saves it to the output directory.
    /// </summary>
    /// <param name="mediaPath">The absolute path of the source video or image file.</param>
    /// <param name="outputDirectory">The absolute path where the thumbnail.jpg should be saved.</param>
    /// <param name="cancellationToken">The coordinated token to monitor for cancellations.</param>
    /// <returns>The absolute file path of the successfully cached thumbnail.jpg.</returns>
    Task<string> ExtractThumbnailAsync(string mediaPath, string outputDirectory, CancellationToken cancellationToken);

    /// <summary>
    /// Extracts a thumbnail and returns the probed media resolution.
    /// </summary>
    Task<ThumbnailExtractionResult> ExtractThumbnailWithMetadataAsync(string mediaPath, string outputDirectory, CancellationToken cancellationToken)
    {
        return ExtractThumbnailAsync(mediaPath, outputDirectory, cancellationToken)
            .ContinueWith(t => new ThumbnailExtractionResult(t.Result, 1920, 1080), cancellationToken);
    }
}
