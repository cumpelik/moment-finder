using MomentFinder.Cloud;
using MomentFinder.Library;
using MomentFinder.Media;

namespace MomentFinder.Tests;

/// <summary>A moment of a 360 video in the cloud as a still picture: a few small reads, not the video.</summary>
[Collection("Cloud")]
public class Still360Tests
{
    [Fact]
    public async Task TheKeyFrameNearestToTheMomentIsReadFromTheIndexWithoutTheVideo()
    {
        Assert.SkipUnless(Rclone.IsAvailable && FFmpeg.IsAvailable, "rclone or ffmpeg is not installed");
        var ct = TestContext.Current.CancellationToken;
        using var lib = new TestLibrary();
        var service = new CloudService(lib.Paths, lib.Db, lib.Repo);
        using var streams = service.Streams;
        var cloud = await service.AddFolderAsync("Home", Path.Combine(lib.Root, "cloud"), null, ct);
        // Two lenses as two video tracks (red and blue, noisy so the frames come before the index, as from the
        // camera), a key frame every second.
        var video = Path.Combine(lib.Root, "VID_1.insv");
        var psi = new System.Diagnostics.ProcessStartInfo("ffmpeg")
        {
            ArgumentList =
            {
                "-v", "error", "-f", "lavfi", "-i", "color=c=red:size=512x512:rate=10:duration=4",
                "-f", "lavfi", "-i", "color=c=blue:size=512x512:rate=10:duration=4",
                "-filter_complex", "[0:v]noise=alls=30:allf=t[a];[1:v]noise=alls=30:allf=t[b]", "-map", "[a]", "-map", "[b]",
                "-c:v", "libx265", "-x265-params", "keyint=10:min-keyint=10:scenecut=0:open-gop=0:log-level=error", "-pix_fmt", "yuv420p",
                "-f", "mp4", video,
            },
        };
        await System.Diagnostics.Process.Start(psi)!.WaitForExitAsync(ct);
        Assert.True(new FileInfo(video).Length > 64 * 1024);
        await service.Rclone.UploadAsync(video, CloudService.Join(cloud.Remote, "360/VID_1.insv"), ct);
        var source = service.AddCloudSource(cloud.Id, "360");
        var item = new MediaItem
        {
            Id = 7, SourceId = source.Id, RelPath = "VID_1.insv", Kind = MediaKind.Video, Size = new FileInfo(video).Length,
            SourceRoot = source.Root, SourceRemote = source.Remote,
        };
        Still360.Dir = Path.Combine(lib.Root, "stills");
        var url = await streams.UrlAsync(item, ct, pieces: true);
        Assert.NotNull(url);

        var steps = new List<double>();
        var picture = await Still360.LoadAsync(item, url, 2300, new Reported(steps), ct);

        Assert.NotNull(picture);
        // The key frame at 2 s, read by itself from the index (kept for the next moment), not by ffmpeg from the file.
        Assert.Equal(2000, picture.AtMs);
        Assert.True(File.Exists(Path.Combine(Still360.Dir, "7_" + item.Size + ".index")));
        Assert.Equal(steps.Order(), steps);
        Assert.Contains(0.75, steps);
        // Both lenses are in it: red in front, blue behind (BGRA).
        var image = picture.Image;
        int Red(int x, int y) => image.Bgra[(y * image.Width + x) * 4 + 2];
        int Blue(int x, int y) => image.Bgra[(y * image.Width + x) * 4];
        var (middle, back) = (image.Width / 2, image.Width / 16);
        Assert.True(Red(middle, image.Height / 2) > 150 && Blue(middle, image.Height / 2) < 100);
        Assert.True(Blue(back, image.Height / 2) > 150 && Red(back, image.Height / 2) < 100);

        // Another moment of the same video: only its key frames are read.
        var again = await Still360.LoadAsync(item, url, 900, null, ct);
        Assert.Equal(1000, again?.AtMs);
    }

    /// <summary>Reports on the calling thread (Progress posts to the thread pool, too late to look at the steps then).</summary>
    private sealed class Reported(List<double> steps) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (steps) steps.Add(value);
        }
    }
}
