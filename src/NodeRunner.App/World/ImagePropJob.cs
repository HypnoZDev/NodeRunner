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

    // Where each step of ImagePropMaker.Model ends, and what it does.
    private static readonly (float End, string Text)[] Steps =
    [
        (0.08f, "Lecture de l'image..."), (0.22f, "Texture..."), (0.25f, "Relief..."), (0.85f, "Forme en relief..."),
        (1f, "Assemblage du modèle..."),
    ];

    private float _lastDone = -1f;
    private double _stepStart;

    // Done, moving on slowly towards the end of the current step meanwhile (some steps take a second): for a bar that
    // keeps moving. now: a clock in seconds.
    public float Shown(double now)
    {
        float done = Done;
        if (done != _lastDone)
        {
            _lastDone = done;
            _stepStart = now;
        }
        float end = Steps.FirstOrDefault(s => s.End > done, Steps[^1]).End;
        return done + (end - done) * 0.9f * (1f - MathF.Exp(-(float)(now - _stepStart) / 0.5f));
    }

    // What the current step does.
    public string StepText => L(Steps.FirstOrDefault(s => s.End > Done, Steps[^1]).Text);

    public bool IsFinished => _work.IsCompleted;

    // The .ydr once made, null meanwhile or after a failure.
    public byte[]? Model => _work.IsCompletedSuccessfully ? _work.Result : null;

    // Why it failed, null while working, after success or once cancelled.
    public string? Error => _work.IsFaulted ? _work.Exception?.GetBaseException().Message ?? L("Création impossible.") : null;

    public void Cancel() => _cancel.Cancel();
}
