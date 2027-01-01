using Microsoft.Extensions.Logging;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Workspace.Forms;
using System.IO.Abstractions;

namespace RDCore.Runtime.Support.Host;

// a picture that the forms of a built or composed program name by its path, as the build read it: the addresses of the modules of the forms that name it, the
// path as they write it, and the file's content. The program reads none of the files of its project where it runs.
internal sealed record class ProgramPicture(IReadOnlyList<string> Forms, string Path, byte[] Content);

// the pictures that a program's RDForms forms name by the path of a file (Icon="assets/app.ico"), for the form host that makes the forms, which reads no file
// of a project. Any other form has its pictures in its own files.
internal static class ProgramPictures
{
    // the pictures of a form of a program run from its source: the files of the folder of the form's project, read when the form is made. One that is not there
    // is logged, and the form is made without it.
    public static IReadOnlyList<FormPicture> OfProject(IFileSystem fileSystem, ILogger logger, Uri module, FormDescriptor form)
    {
        if (DocumentOf(form) is not { } document || FolderOf(module) is not { } folder)
        {
            return [];
        }

        var pictures = new PictureFiles(fileSystem, folder).PicturesOf(document, out var problems);
        foreach (var problem in problems)
        {
            logger.LogWarning("🖼️ {form}: {problem}", SymbolUri.ModuleNameOf(module), problem);
        }

        return pictures;
    }

    // the pictures of a form of a built or composed program.
    public static IReadOnlyList<FormPicture> OfProgram(IReadOnlyList<ProgramPicture> pictures, Uri module)
        => [.. pictures.Where(picture => picture.Forms.Contains(module.AbsoluteUri, StringComparer.Ordinal))
            .Select(picture => new FormPicture(picture.Path, picture.Content))];

    // the pictures of every form of a loaded program, each file once, and what is wrong with those that are not there, named with their form's module.
    public static IReadOnlyList<ProgramPicture> Of(IFileSystem fileSystem, ProgramImage image, out IReadOnlyList<string> problems)
    {
        var (found, wrong) = (new List<(Uri Project, string Form, FormPicture Picture)>(), new List<string>());
        foreach (var (address, form) in image.Forms.OrderBy(form => form.Key, StringComparer.Ordinal))
        {
            var module = new Uri(address);
            if (DocumentOf(form) is not { } document || FolderOf(module) is not { } folder)
            {
                continue;
            }

            found.AddRange(new PictureFiles(fileSystem, folder).PicturesOf(document, out var of)
                .Select(picture => (SymbolUri.ProjectRootOf(module), address, picture)));
            wrong.AddRange(of.Select(problem => $"{SymbolUri.ModuleNameOf(module)}: {problem}"));
        }

        problems = wrong;
        return [.. found.GroupBy(each => (each.Project.AbsoluteUri, each.Picture.Path))
            .Select(file => new ProgramPicture([.. file.Select(each => each.Form)], file.Key.Path, file.First().Picture.Content))];
    }

    private static string? DocumentOf(FormDescriptor form) => form.Kind == FormDesignerKind.RDForms ? form.DesignerText : null;

    // the folder of the project a module is addressed under; none for a module of no file, or of a folder of another platform.
    private static string? FolderOf(Uri module)
        => SymbolUri.ProjectRootOf(module) is { IsFile: true } root && SymbolUri.FolderOf(root) is var folder && Path.IsPathFullyQualified(folder) ? folder : null;
}
