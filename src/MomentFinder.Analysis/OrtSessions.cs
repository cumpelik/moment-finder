using Microsoft.ML.OnnxRuntime;

namespace MomentFinder.Analysis;

/// <summary>
/// Creates ONNX Runtime sessions on the best hardware of the computer and falls back to the CPU when the
/// accelerator does not start (old driver, unsupported operator). MOMENTFINDER_DEVICE=cpu forces the CPU.
/// </summary>
public static class OrtSessions
{
    static OrtSessions()
    {
        // Warnings of the device discovery (e.g. in a VM) are noise for the user.
        var options = new EnvironmentCreationOptions { logLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        OrtEnv.CreateInstanceWithOptions(ref options);
    }

    public static (InferenceSession Session, string Device) Create(string modelPath, bool preferAccelerator)
    {
        var forceCpu = string.Equals(Environment.GetEnvironmentVariable("MOMENTFINDER_DEVICE"), "cpu", StringComparison.OrdinalIgnoreCase);
        if (preferAccelerator && !forceCpu)
        {
            foreach (var (device, configure) in Accelerators())
            {
                SessionOptions? options = null;
                try
                {
                    options = BaseOptions();
                    configure(options);
                    return (new InferenceSession(modelPath, options), device);
                }
                catch (Exception e) when (e is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException or NotSupportedException)
                {
                    // Next one, at the end the CPU.
                }
                finally
                {
                    options?.Dispose();
                }
            }
        }
        using var cpu = BaseOptions();
        return (new InferenceSession(modelPath, cpu), "CPU");
    }

    private static SessionOptions BaseOptions()
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            // Half of the cores: the analysis runs in the background while the user browses and plays videos.
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
        };
        // Its threads sleep between the runs. By default they go on turning for a while after each run, waiting for
        // the next one: cores kept busy at the window's own priority, with nothing to compute.
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return options;
    }

    private static IEnumerable<(string Device, Action<SessionOptions> Configure)> Accelerators()
    {
#if ORT_DIRECTML
        yield return ("DirectML", o =>
        {
            // Required by the DirectML provider.
            o.EnableMemoryPattern = false;
            o.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            o.AppendExecutionProvider_DML(0);
        });
#endif
#if ORT_CUDA
        yield return ("CUDA", o => o.AppendExecutionProvider_CUDA(0));
#endif
        if (OperatingSystem.IsMacOS())
            yield return ("CoreML", o => o.AppendExecutionProvider_CoreML(CoreMLFlags.COREML_FLAG_CREATE_MLPROGRAM));
    }
}

/// <summary>
/// A model that outlives a lost graphics card. Windows takes the card away from a program when its driver restarts
/// (a hang, an update, sleep, another program's crash): every later run then fails with "The GPU device instance has
/// been suspended" (DXGI 887A0005 and its kin), and the analysis stood still on it. The session is made again on the
/// card; when the card fails again at once, the model goes on on the CPU.
/// </summary>
public sealed class OrtModel : IDisposable
{
    private readonly string _path;
    private readonly bool _preferAccelerator;

    public InferenceSession Session { get; private set; }
    public string Device { get; private set; }

    public OrtModel(string modelPath, bool preferAccelerator)
    {
        _path = modelPath;
        _preferAccelerator = preferAccelerator;
        (Session, Device) = OrtSessions.Create(modelPath, preferAccelerator);
    }

    /// <summary>Not thread safe: the callers run a model under their own lock.</summary>
    public T Run<T>(Func<InferenceSession, T> run)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return run(Session);
            }
            catch (OnnxRuntimeException e) when (Device != "CPU" && IsDeviceLost(e) && attempt < 2)
            {
                Session.Dispose();
                (Session, Device) = OrtSessions.Create(_path, _preferAccelerator && attempt == 0);
            }
        }
    }

    /// <summary>A new session on the same hardware, after a failed run that may have left the old one broken.</summary>
    public void Renew()
    {
        Session.Dispose();
        (Session, Device) = OrtSessions.Create(_path, _preferAccelerator);
    }

    private static bool IsDeviceLost(OnnxRuntimeException e) =>
        e.Message.Contains("887A00", StringComparison.OrdinalIgnoreCase) ||
        e.Message.Contains("device instance has been suspended", StringComparison.OrdinalIgnoreCase) ||
        e.Message.Contains("device has been removed", StringComparison.OrdinalIgnoreCase);

    public void Dispose() => Session.Dispose();
}
