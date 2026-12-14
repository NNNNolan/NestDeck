using Remote.UI.Styles;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Remote.UI.Models.Sftp;
using Remote.UI.Resources;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Sftp;

internal interface IFileOperationPrompt
{
    Task<bool> ConfirmDeleteAsync(
        Visual owner,
        FileOperationContext context);

    Task<string?> RequestRenameAsync(
        Visual owner,
        FileOperationContext context);

    Task<string?> RequestNewFolderAsync(
        Visual owner,
        FileOperationContext context);

    Task<string?> RequestCopyDestinationAsync(
        Visual owner,
        FileOperationContext context);
}

internal sealed class ArcFileOperationPrompt : IFileOperationPrompt
{
    public static ArcFileOperationPrompt Instance { get; } = new();

    public async Task<bool> ConfirmDeleteAsync(
        Visual owner,
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);

        var title = context.Items.Count == 1
            ? Strings.Get("SftpFileDeleteSingleTitle")
            : Strings.Format(
                "SftpFileDeleteMultipleTitle",
                context.Items.Count);
        var content = BuildContextContent(context, includeItems: true);
        content.Children.Add(new TextBlock
        {
            Text = Strings.Get(context.HasOnlyFiles ? "SftpFileDeleteImpact" : "SftpDeleteTreeImpact"),
            TextWrapping = TextWrapping.Wrap,
        });

        var result = await Arc.Dialog.ShowAsync(
            owner,
            title,
            content,
            null,
            new Arc.DialogAction(
                Strings.Get("Cancel"),
                false,
                Arc.ButtonVariant.Secondary),
            new Arc.DialogAction(
                SftpText.Delete,
                true,
                Arc.ButtonVariant.Danger));
        return result is true;
    }

    public async Task<string?> RequestRenameAsync(
        Visual owner,
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);
        if (!context.HasRenamableItem)
        {
            return null;
        }

        var source = context.Items[0];
        var content = BuildContextContent(context, includeItems: false);
        var input = new Arc.Input
        {
            Label = SftpText.NewName,
            Text = source.Name,
            MaxLength = 255,
        };
        content.Children.Add(input);

        var result = await Arc.Dialog.ShowAsync(
            owner,
            Strings.Get("SftpFileRenameTitle"),
            content,
            null,
            new Arc.DialogAction(
                Strings.Get("Cancel"),
                false,
                Arc.ButtonVariant.Secondary),
            new Arc.DialogAction(
                Strings.Get("Save"),
                true,
                Arc.ButtonVariant.Primary));
        return result is true ? input.Text : null;
    }

    public async Task<string?> RequestCopyDestinationAsync(
        Visual owner,
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);
        if (!context.HasOnlyFiles)
        {
            return null;
        }

        var title = context.Items.Count == 1
            ? Strings.Get("SftpFileCopySingleTitle")
            : Strings.Format(
                "SftpFileCopyMultipleTitle",
                context.Items.Count);
        var content = BuildContextContent(context, includeItems: true);
        var input = new Arc.Input
        {
            Label = SftpText.DestinationFolder,
            Placeholder = SftpText.DestinationPlaceholder,
        };
        content.Children.Add(input);

        var result = await Arc.Dialog.ShowAsync(
            owner,
            title,
            content,
            null,
            new Arc.DialogAction(
                Strings.Get("Cancel"),
                false,
                Arc.ButtonVariant.Secondary),
            new Arc.DialogAction(
                SftpText.Copy,
                true,
                Arc.ButtonVariant.Primary));
        return result is true ? input.Text : null;
    }

    public async Task<string?> RequestNewFolderAsync(
        Visual owner,
        FileOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);

        var content = BuildContextContent(context, includeItems: false);
        var input = new Arc.Input
        {
            Label = SftpText.FolderName,
            MaxLength = 255,
        };
        content.Children.Add(input);

        var result = await Arc.Dialog.ShowAsync(
            owner,
            SftpText.NewFolder,
            content,
            null,
            new Arc.DialogAction(
                Strings.Get("Cancel"),
                false,
                Arc.ButtonVariant.Secondary),
            new Arc.DialogAction(
                SftpText.Create,
                true,
                Arc.ButtonVariant.Primary));
        return result is true ? input.Text : null;
    }

    private static StackPanel BuildContextContent(
        FileOperationContext context,
        bool includeItems)
    {
        var content = new StackPanel
        {
            Width = 420,
            Spacing = 10,
        };

        if (context.Host is { } host)
        {
            content.Children.Add(Field(
                SftpText.Endpoint,
                $"{host.Name}\n{host.Address} {host.Port}"));
        }

        content.Children.Add(Field(
            SftpText.Location,
            context.SourceDirectory,
            monospace: true));

        if (includeItems)
        {
            var items = new StackPanel { Spacing = 4 };
            foreach (var item in context.Items)
            {
                var name = new TextBlock
                {
                    Text = item.Name,
                    [!TextBlock.FontSizeProperty] = Palette.UiFontSize(13),
                    TextWrapping = TextWrapping.Wrap,
                };
                Paint(name, "Ink");
                items.Children.Add(name);
            }

            content.Children.Add(new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    Label(SftpText.FileList),
                    new Arc.ScrollArea
                    {
                        Content = items,
                        MaxHeight = 180,
                    },
                },
            });
        }

        return content;
    }

    private static TextBlock Label(string text)
    {
        var label = new TextBlock
        {
            Text = text,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
        };
        Paint(label, "Muted");
        return label;
    }

    private static Control Field(
        string label,
        string value,
        bool monospace = false)
    {
        var labelBlock = new TextBlock
        {
            Text = label,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
            MinWidth = 96,
            VerticalAlignment = VerticalAlignment.Top,
        };
        Paint(labelBlock, "Muted");

        var valueBlock = new TextBlock
        {
            Text = value,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(13),
            TextWrapping = TextWrapping.Wrap,
        };
        if (monospace)
        {
            valueBlock.FontFamily =
                new FontFamily("Cascadia Mono,Consolas,monospace");
        }

        Paint(valueBlock, "Ink");

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 16,
            Children = { labelBlock, valueBlock },
        };
        Grid.SetColumn(valueBlock, 1);
        return row;
    }

    private static void Paint(
        Control control,
        string resource)
    {
        control.Bind(
            TextBlock.ForegroundProperty,
            new DynamicResourceExtension(resource));
    }
}
