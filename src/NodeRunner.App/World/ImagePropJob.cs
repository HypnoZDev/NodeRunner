using NodeRunner.Editor;

namespace NodeRunner.App.World;

// A plaque's model being made from an image in the background (ImagePropMaker.Model), with how far it has got.
internal sealed class ImagePropJob
{
    private readonly Task<byte[]> _work;
    private readonly CancellationTokenSource _cancel = new();
    private float _done;

    public ImagePropJob(string image, ImageProp.Options options, int material)
    {
        Image = image;
        Options = options;
        _work = Task.Run(() => ImagePropMaker.Model(image, options, material, done => Volatile.Write(ref _done, done), _cancel.Token));
    }

    public string Image { get; }
    public ImageProp.Options Options { get; }

    // From 0 to 1.
    public float Done => Volatile.Read(ref _done);

    public bool IsFinished => _work.IsCompleted;

    // The .ydr once made, null meanwhile or after a failure.
    public byte[]? Model => _work.IsCompletedSuccessfully ? _work.Result : null;

    // Why it failed, null while working, after success or once cancelled.
    public string? Error => _work.IsFaulted ? _work.Exception?.GetBaseException().Message ?? L("Création impossible.") : null;

    public void Cancel() => _cancel.Cancel();
}
