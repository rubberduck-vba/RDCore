using RDCore.SDK.Extensibility.Annotations;

namespace RDCore.LanguageServer;

/// <summary>
/// The annotations the language server knows: those each extension of the platform declares, as its manifest carries them, the core extension's among
/// them.
/// </summary>
internal sealed class PlatformAnnotations
{
    private readonly Lock _lock = new();
    private readonly List<AnnotationSet> _sets = [];
    private AnnotationCatalogue _catalogue = new([]);

    public AnnotationCatalogue Catalogue => Volatile.Read(ref _catalogue);

    // a request reads the catalogue as it is when it starts: the sets are added as the platform is assembled, while requests may already be answered.
    public void Add(AnnotationSet annotations)
    {
        ArgumentNullException.ThrowIfNull(annotations);
        lock (_lock)
        {
            _sets.Add(annotations);
            Volatile.Write(ref _catalogue, new AnnotationCatalogue([.. _sets]));
        }
    }
}
