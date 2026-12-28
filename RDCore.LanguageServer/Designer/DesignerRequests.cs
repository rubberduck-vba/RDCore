using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol.Server.Capabilities;
using RDCore.Forms.Design;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server;
using System.Globalization;
using System.Text.Json;

namespace RDCore.LanguageServer.Designer;

// rdcore/designer/*: what a form designer asks. Each request has the whole text of the form's document, and nothing is kept of it but the picture's process.
internal sealed class DesignerRequests(FormDrawing drawing, ILogger<DesignerRequests> logger)
{
    // the messages are the Protocols package's, read and written as a client that has only that package does.
    public void Configure(IRDCoreLSPHandlerConfigurationBuilder builder)
    {
        Answer<DesignerShowParams, DesignerShowResult>(RDCorePlatformProtocol.DesignerShow, ShowAsync);
        Answer<DesignerPropertiesParams, DesignerPropertiesResult>(RDCorePlatformProtocol.DesignerProperties, (request, _) => Task.FromResult(PropertiesOf(request)));

        void Answer<TParams, TResult>(string method, Func<TParams, CancellationToken, Task<TResult>> handler) where TParams : new()
            => builder.WithJsonRequest(method, async (parameters, token) => JsonSerializer.SerializeToElement(
                await handler(parameters is { } sent ? sent.Deserialize<TParams>(RDCorePlatformJson.Options) ?? new() : new(), token), RDCorePlatformJson.Options));
    }

    // says in the answer to initialize which of the requests are answered.
    public static void Declare(ServerCapabilities capabilities)
    {
        capabilities.Experimental ??= new Dictionary<string, JToken>();
        capabilities.Experimental[RDCorePlatformProtocol.DesignerCapability] = JToken.Parse(
            JsonSerializer.Serialize(new DesignerServerCapability { Version = DesignerServerCapability.Preview }, RDCorePlatformJson.Options));
    }

    public async Task<DesignerShowResult> ShowAsync(DesignerShowParams request, CancellationToken token)
    {
        if (request.Scale is not (> 0 and <= 8))
        {
            logger.LogWarning("rdcore/designer/show: a form is not drawn at scale {scale}.", request.Scale);
            return new DesignerShowResult { Problem = DesignerMessages.CannotDraw };
        }

        if (await drawing.DrawAsync(request, token) is not { } shown)
        {
            return new DesignerShowResult { Problem = DesignerMessages.CannotDraw };
        }

        if (shown.Picture is null)
        {
            return shown with { Problem = DesignerMessages.NoForm };
        }

        var lines = TextLines.Of(request.Text);
        var elements = FormDesign.Elements(request.Text).ToLookup(element => element.Control);
        return shown with
        {
            Controls = [.. shown.Controls.Select(control => control with
            {
                Range = elements[control.Control is { } name ? Named(name) : null].FirstOrDefault() is { } element
                    ? new SourceRange(lines.PositionOf(element.Offset), lines.PositionOf(element.Offset + element.Length))
                    : null,
            })],
        };
    }

    public static DesignerPropertiesResult PropertiesOf(DesignerPropertiesParams request)
        => FormDesign.PropertiesOf(request.Text, [.. request.Controls.Select(Named)], CultureInfo.CurrentUICulture) is not { } properties
            ? new DesignerPropertiesResult { Problem = DesignerMessages.NoProperties }
            : new DesignerPropertiesResult
            {
                Properties = [.. properties.Select(property => new DesignerProperty
                {
                    Name = property.Name,
                    Category = property.Category,
                    Description = property.Description,
                    Value = property.Value,
                    IsDefault = property.IsDefault,
                    Editor = property.Editor switch
                    {
                        DesignEditor.Text => DesignerEditor.Text,
                        DesignEditor.Number => DesignerEditor.Number,
                        DesignEditor.YesNo => DesignerEditor.YesNo,
                        DesignEditor.Choice => DesignerEditor.Choice,
                        DesignEditor.Color => DesignerEditor.Color,
                        DesignEditor.Font => DesignerEditor.Font,
                        _ => DesignerEditor.None,
                    },
                    Choices = [.. property.Choices.Select(choice => new DesignerChoice { Value = choice.Value, Label = choice.Label })],
                    IsReadOnly = property.IsReadOnly,
                })],
            };

    private static DesignControl Named(DesignerControlName control) => new(control.Name, control.Index);
}
