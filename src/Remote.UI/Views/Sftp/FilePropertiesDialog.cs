using Remote.UI.Styles;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Remote.Core.Files;
using Remote.UI.Models.Sftp;
using Remote.UI.Resources;
using Remote.UI.ViewModels.Sftp;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Sftp;

internal static class FilePropertiesDialog
{
    private const double ContentWidth = 380;
    private const string PermissionColumns = "84,44,44,44,128";
    private const double PermissionColumnSpacing = 6;

    private static readonly FontFamily MonospaceFont =
        new("Cascadia Mono,Consolas,monospace");

    public static Task ShowAsync(
        Visual owner,
        FileOperationContext context,
        FileEntry entry)
    {
        return ShowAsyncCore(
            owner,
            pane: null,
            context,
            activation: default,
            entry);
    }

    public static Task ShowAsync(
        Visual owner,
        SftpPaneViewModel pane,
        FileOperationContext context,
        ViewActivationToken activation,
        FileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);
        return ShowAsyncCore(owner, pane, context, activation, entry);
    }

    private static async Task ShowAsyncCore(
        Visual owner,
        SftpPaneViewModel? pane,
        FileOperationContext context,
        ViewActivationToken activation,
        FileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);

        var editor = entry.UnixMode is { } mode
            ? new PermissionEditorViewModel(
                mode,
                pane?.CanEditPermissions(context, entry) == true)
            : null;
        var currentEntry = entry;
        var dialog = new Arc.Dialog
        {
            Title = Strings.Format(
                "SftpFilePropertiesTitle",
                entry.Name),
            Content = BuildContent(context, entry, editor),
        };
        using var dialogCancellation = new CancellationTokenSource();
        var applying = false;
        var closeRequested = false;
        var requiresReopen = false;

        void Close()
        {
            dialogCancellation.Cancel();
            dialog.Close(false);
        }

        void UpdateActions()
        {
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            if (requiresReopen ||
                editor is not { CanEdit: true, HasChanges: true })
            {
                var close = new Arc.Button
                {
                    Content = Strings.Get("Close"),
                    Variant = Arc.ButtonVariant.Primary,
                    Size = Arc.ControlSize.Small,
                };
                close.Click += (_, _) => Close();
                actions.Children.Add(close);
                dialog.Actions = actions;
                return;
            }

            var cancel = new Arc.Button
            {
                Content = Strings.Get("Cancel"),
                Variant = Arc.ButtonVariant.Secondary,
                Size = Arc.ControlSize.Small,
            };
            cancel.Click += (_, _) => Close();

            var apply = new Arc.Button
            {
                Content = Strings.Get("SftpFilePermissionApply"),
                Variant = Arc.ButtonVariant.Primary,
                IsEnabled = editor.CanApply,
                Size = Arc.ControlSize.Small,
            };
            apply.Click += async (_, _) =>
            {
                if (await ApplyAsync() &&
                    !dialogCancellation.IsCancellationRequested)
                {
                    dialog.Close(true);
                }
            };

            actions.Children.Add(cancel);
            actions.Children.Add(apply);
            dialog.Actions = actions;
        }

        async Task<bool> ApplyAsync()
        {
            if (editor is null ||
                pane is null ||
                applying ||
                !editor.CanApply ||
                dialogCancellation.IsCancellationRequested)
            {
                return false;
            }

            if (!activation.IsCurrent ||
                !pane.IsFileOperationContextCurrent(context))
            {
                editor.SetError(SftpFileOperationText.Failure(
                    FileOperationCommand.Permissions,
                    SftpFileOperationFailure.ContextExpired));
                Close();
                return false;
            }

            applying = true;
            editor.SetSaving(true);
            editor.SetError(null);
            try
            {
                var result = await pane.SetPermissionsAsync(
                    context,
                    currentEntry,
                    editor.Mode,
                    cancellationToken: dialogCancellation.Token,
                    isViewCurrent: () => activation.IsCurrent);
                if (dialogCancellation.IsCancellationRequested)
                {
                    return false;
                }

                if (!activation.IsCurrent ||
                    !pane.IsFileOperationResultContextCurrent(context))
                {
                    closeRequested = true;
                    editor.LockEditing();
                    editor.SetError(SftpFileOperationText.Failure(
                        FileOperationCommand.Permissions,
                        SftpFileOperationFailure.ContextExpired));
                    return false;
                }

                if (result is null)
                {
                    closeRequested = true;
                    editor.LockEditing();
                    editor.SetError(SftpFileOperationText.Failure(
                        FileOperationCommand.Permissions,
                        SftpFileOperationFailure.ContextExpired));
                    return false;
                }

                var failed = result.Operation.Items
                    .FirstOrDefault(static item =>
                        item.State != SftpOperationItemState.Succeeded);
                if (failed is not null)
                {
                    var notice = SftpFileOperationText.Describe(
                        FileOperationCommand.Permissions,
                        result.Operation);
                    requiresReopen = true;
                    editor.LockEditing();
                    editor.SetError(notice.Detail ?? notice.Title);
                    return false;
                }

                if (result.Entry?.UnixMode is not { } savedMode)
                {
                    requiresReopen = true;
                    editor.LockEditing();
                    editor.SetError(Strings.Get("TransferNeedsReview"));
                    return false;
                }

                ApplyServerEntry(result.Entry);
                if (result.Operation.RefreshFailed)
                {
                    requiresReopen = true;
                    editor.LockEditing();
                    editor.SetError(Strings.Get(
                        "SftpFileOperationRefreshFailed"));
                    return false;
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                if (!dialogCancellation.IsCancellationRequested)
                {
                    requiresReopen = true;
                    editor.LockEditing();
                    editor.SetError(SftpFileOperationText.Failure(
                        FileOperationCommand.Permissions,
                        SftpFileOperationFailure.Canceled));
                }

                return false;
            }
            catch (Exception exception)
            {
                var error = SftpErrorPresenter.ForDirectory(exception);
                requiresReopen = true;
                editor.LockEditing();
                editor.SetError(
                    error.Detail ??
                    Strings.Get(error.MessageKey));
                return false;
            }
            finally
            {
                applying = false;
                editor.SetSaving(false);
                UpdateActions();
                if (closeRequested)
                {
                    dialog.Close(false);
                }
            }
        }

        void ApplyServerEntry(FileEntry actual)
        {
            if (editor is null ||
                actual.UnixMode is not { } actualMode)
            {
                return;
            }

            currentEntry = actual;
            editor.MarkSaved(actualMode);
            dialog.Content = BuildContent(context, actual, editor);
        }

        PropertyChangedEventHandler? editorChanged = null;
        if (editor is not null)
        {
            editorChanged = (_, args) =>
            {
                if (args.PropertyName is
                    nameof(PermissionEditorViewModel.HasChanges) or
                    nameof(PermissionEditorViewModel.CanApply) or
                    nameof(PermissionEditorViewModel.IsSaving) or
                    "")
                {
                    UpdateActions();
                }
            };
            editor.PropertyChanged += editorChanged;
        }

        void OnOwnerDetached(
            object? sender,
            VisualTreeAttachmentEventArgs args)
        {
            dialogCancellation.Cancel();
            if (applying)
            {
                closeRequested = true;
            }
        }

        owner.DetachedFromVisualTree += OnOwnerDetached;
        dialog.Closing += (_, args) =>
        {
            dialogCancellation.Cancel();
            if (applying)
            {
                closeRequested = true;
                args.Cancel = true;
            }
        };
        UpdateActions();
        try
        {
            await dialog.ShowAsync(owner);
        }
        finally
        {
            if (editorChanged is not null)
            {
                editor!.PropertyChanged -= editorChanged;
            }

            owner.DetachedFromVisualTree -= OnOwnerDetached;
        }
    }

    internal static Control BuildContent(
        FileOperationContext context,
        FileEntry entry) =>
        BuildContent(context, entry, editor: null);

    internal static Control BuildContent(
        FileOperationContext context,
        FileEntry entry,
        PermissionEditorViewModel? editor)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);

        var content = new StackPanel
        {
            Width = ContentWidth,
            Spacing = 8,
        };
        content.Children.Add(Heading(entry));

        var details = new StackPanel { Spacing = 8 };
        if (!string.IsNullOrWhiteSpace(context.SourceDirectory))
        {
            details.Children.Add(ReadOnlyField(
                SftpText.Location,
                context.SourceDirectory,
                monospace: true));
        }

        if (entry.Kind == FileEntryKind.File && entry.Size >= 0)
        {
            details.Children.Add(ReadOnlyField(
                SftpText.Size,
                SftpFileItemViewModel.FormatBytes(entry.Size)));
        }

        if (entry.UserId is { } userId)
        {
            details.Children.Add(ReadOnlyField(
                SftpText.OwnerUid,
                userId.ToString(Strings.Culture)));
        }

        if (entry.GroupId is { } groupId)
        {
            details.Children.Add(ReadOnlyField(
                SftpText.GroupGid,
                groupId.ToString(Strings.Culture)));
        }

        if (details.Children.Count > 0)
        {
            content.Children.Add(details);
        }

        if (entry.UnixMode is { } unixMode)
        {
            editor ??= new PermissionEditorViewModel(
                unixMode,
                canEdit: false);
            content.Children.Add(Separator());
            content.Children.Add(PermissionSection(editor));
        }

        return content;
    }

    private static Control Heading(FileEntry entry)
    {
        var name = new TextBlock
        {
            Text = entry.Name,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(18),
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Paint(name, TextBlock.ForegroundProperty, "Ink");

        var heading = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
        };
        heading.Children.Add(SftpFileSymbols.CreateIcon(entry));
        Grid.SetColumn(name, 1);
        heading.Children.Add(name);
        return heading;
    }

    private static Control PermissionSection(
        PermissionEditorViewModel editor)
    {
        var owner = SftpText.Owner;
        var group = Strings.Get("SftpFilePermissionGroup");
        var others = Strings.Get("SftpFilePermissionOthers");
        var rows = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                PermissionRow(
                    owner,
                    editor,
                    nameof(PermissionEditorViewModel.OwnerRead),
                    nameof(PermissionEditorViewModel.OwnerWrite),
                    nameof(PermissionEditorViewModel.OwnerExecute),
                    nameof(PermissionEditorViewModel.OwnerSetUid),
                    Strings.Get("SftpFilePermissionSetUid"),
                    UnixFileMode.UserRead,
                    UnixFileMode.UserWrite,
                    UnixFileMode.UserExecute,
                    UnixFileMode.SetUser),
                PermissionRow(
                    group,
                    editor,
                    nameof(PermissionEditorViewModel.GroupRead),
                    nameof(PermissionEditorViewModel.GroupWrite),
                    nameof(PermissionEditorViewModel.GroupExecute),
                    nameof(PermissionEditorViewModel.GroupSetGid),
                    Strings.Get("SftpFilePermissionSetGid"),
                    UnixFileMode.GroupRead,
                    UnixFileMode.GroupWrite,
                    UnixFileMode.GroupExecute,
                    UnixFileMode.SetGroup),
                PermissionRow(
                    others,
                    editor,
                    nameof(PermissionEditorViewModel.OtherRead),
                    nameof(PermissionEditorViewModel.OtherWrite),
                    nameof(PermissionEditorViewModel.OtherExecute),
                    nameof(PermissionEditorViewModel.OtherStickyBit),
                    Strings.Get("SftpFilePermissionSticky"),
                    UnixFileMode.OtherRead,
                    UnixFileMode.OtherWrite,
                    UnixFileMode.OtherExecute,
                    UnixFileMode.StickyBit),
            },
        };

        return new StackPanel
        {
            Spacing = 8,
            Children =
            {
                PermissionHeader(),
                rows,
                PermissionOctal(editor),
                PermissionError(editor),
            },
        };
    }

    private static Control PermissionHeader()
    {
        var title = new TextBlock
        {
            Text = SftpText.Permissions,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Paint(title, TextBlock.ForegroundProperty, "Ink");

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(PermissionColumns),
            ColumnSpacing = PermissionColumnSpacing,
        };
        row.Children.Add(title);
        AddPermissionHeader(row, "R", column: 1);
        AddPermissionHeader(row, "W", column: 2);
        AddPermissionHeader(row, "X", column: 3);
        return row;
    }

    private static void AddPermissionHeader(
        Grid row,
        string label,
        int column)
    {
        var text = new TextBlock
        {
            Text = label,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Paint(text, TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetName(text, $"Permission {label}");
        Grid.SetColumn(text, column);
        row.Children.Add(text);
    }

    private static Control PermissionRow(
        string group,
        PermissionEditorViewModel editor,
        string readProperty,
        string writeProperty,
        string executeProperty,
        string specialProperty,
        string specialLabel,
        UnixFileMode readFlag,
        UnixFileMode writeFlag,
        UnixFileMode executeFlag,
        UnixFileMode specialFlag)
    {
        var labelBlock = new TextBlock
        {
            Text = group,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Paint(labelBlock, TextBlock.ForegroundProperty, "Muted");

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(PermissionColumns),
            ColumnSpacing = PermissionColumnSpacing,
        };
        row.Children.Add(labelBlock);
        AddChoice(
            row,
            PermissionChoice(
                editor,
                readProperty,
                group,
                "R",
                readFlag),
            column: 1);
        AddChoice(
            row,
            PermissionChoice(
                editor,
                writeProperty,
                group,
                "W",
                writeFlag),
            column: 2);
        AddChoice(
            row,
            PermissionChoice(
                editor,
                executeProperty,
                group,
                "X",
                executeFlag),
            column: 3);
        AddChoice(
            row,
            PermissionChoice(
                editor,
                specialProperty,
                group,
                specialLabel,
                specialFlag),
            column: 4);

        return row;
    }

    private static void AddChoice(
        Grid row,
        Arc.Checkbox checkbox,
        int column)
    {
        Grid.SetColumn(checkbox, column);
        row.Children.Add(checkbox);
    }

    private static Arc.Checkbox PermissionChoice(
        PermissionEditorViewModel editor,
        string property,
        string group,
        string label,
        UnixFileMode flag)
    {
        var checkbox = new Arc.Checkbox
        {
            Content = label,
            IsChecked = editor.Mode.HasFlag(flag),
            IsEnabled = editor.IsInputEnabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        checkbox.Bind(
            ToggleButton.IsCheckedProperty,
            new Binding(property)
            {
                Source = editor,
                Mode = BindingMode.TwoWay,
            });
        checkbox.Bind(
            InputElement.IsEnabledProperty,
            new Binding(nameof(PermissionEditorViewModel.IsInputEnabled))
            {
                Source = editor,
            });
        AutomationProperties.SetName(checkbox, $"{group} {label}");
        return checkbox;
    }

    private static Control PermissionOctal(
        PermissionEditorViewModel editor)
    {
        var label = Strings.Get("SftpFilePermissionOctal");
        var input = new Arc.Input
        {
            Text = editor.OctalText,
            IsReadOnly = editor.IsOctalReadOnly,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(13),
            FontFamily = MonospaceFont,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxLength = 4,
        };
        input.Bind(
            TextBox.TextProperty,
            new Binding(nameof(PermissionEditorViewModel.OctalText))
            {
                Source = editor,
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
            });
        input.Bind(
            TextBox.IsReadOnlyProperty,
            new Binding(nameof(PermissionEditorViewModel.IsOctalReadOnly))
            {
                Source = editor,
            });
        AutomationProperties.SetName(input, label);
        return Field(label, input);
    }

    private static Control PermissionError(
        PermissionEditorViewModel editor)
    {
        var error = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
            IsVisible = editor.HasError,
        };
        error.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(PermissionEditorViewModel.ErrorMessage))
            {
                Source = editor,
            });
        error.Bind(
            Visual.IsVisibleProperty,
            new Binding(nameof(PermissionEditorViewModel.HasError))
            {
                Source = editor,
            });
        Paint(error, TextBlock.ForegroundProperty, "Amber");
        return error;
    }

    private static Control ReadOnlyField(
        string label,
        string value,
        bool monospace = false)
    {
        var text = new TextBlock
        {
            Text = value,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(13),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (monospace)
        {
            text.FontFamily = MonospaceFont;
        }

        Paint(text, TextBlock.ForegroundProperty, "Ink");
        return Field(label, text);
    }

    private static Control Field(string label, Control value)
    {
        var labelBlock = new TextBlock
        {
            Text = label,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(12),
            MinWidth = 96,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Paint(labelBlock, TextBlock.ForegroundProperty, "Muted");

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("96,*"),
            ColumnSpacing = 12,
        };
        row.Children.Add(labelBlock);
        Grid.SetColumn(value, 1);
        value.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(value);
        return row;
    }

    private static Control Separator()
    {
        var line = new Border
        {
            Height = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        Paint(line, Border.BackgroundProperty, "Hairline");
        return line;
    }

    private static void Paint(
        Control control,
        AvaloniaProperty property,
        string resource)
    {
        control.Bind(property, new DynamicResourceExtension(resource));
    }
}
