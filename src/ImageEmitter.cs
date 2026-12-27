namespace Sablec;

public static class ImageEmitter
{
    public static ImageBuild Build(Analyzer analyzer, Compilation comp, EmitOptions options)
        => ImageBuilder.Build(analyzer, comp, options);
}
