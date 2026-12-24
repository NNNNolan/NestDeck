using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Files;
using NestDeck.ViewModels.Sftp;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class PermissionEditorUiTests
{
    [DataTestMethod]
    [DataRow("0000", false, false, false)]
    [DataRow("0644", false, false, false)]
    [DataRow("4755", true, false, false)]
    [DataRow("2755", false, true, false)]
    [DataRow("1755", false, false, true)]
    public void OctalModes_MapSpecialBitsAndRemainExact(
        string octal,
        bool setUid,
        bool setGid,
        bool sticky)
    {
        var mode = (UnixFileMode)Convert.ToInt32(octal, 8);
        var editor = new PermissionEditorViewModel(
            mode,
            canEdit: true);

        Assert.AreEqual(octal, editor.OctalText);
        Assert.AreEqual(mode, editor.Mode);
        Assert.AreEqual(setUid, editor.OwnerSetUid);
        Assert.AreEqual(setGid, editor.GroupSetGid);
        Assert.AreEqual(sticky, editor.OtherStickyBit);
        Assert.IsTrue(editor.IsOctalValid);
        Assert.IsFalse(editor.HasChanges);
        Assert.IsFalse(editor.CanApply);
    }

    [TestMethod]
    public void OctalInput_UpdatesAllFlagsAndCheckboxesUpdateOctal()
    {
        var editor = new PermissionEditorViewModel(
            (UnixFileMode)Convert.ToInt32("0644", 8),
            canEdit: true);

        editor.OctalText = "4755";

        Assert.AreEqual(
            (UnixFileMode)Convert.ToInt32("4755", 8),
            editor.Mode);
        Assert.IsTrue(editor.OwnerRead);
        Assert.IsTrue(editor.OwnerWrite);
        Assert.IsTrue(editor.OwnerExecute);
        Assert.IsTrue(editor.OwnerSetUid);
        Assert.IsTrue(editor.GroupRead);
        Assert.IsFalse(editor.GroupWrite);
        Assert.IsTrue(editor.GroupExecute);
        Assert.IsFalse(editor.GroupSetGid);
        Assert.IsTrue(editor.OtherRead);
        Assert.IsFalse(editor.OtherWrite);
        Assert.IsTrue(editor.OtherExecute);
        Assert.IsFalse(editor.OtherStickyBit);

        editor.OwnerExecute = false;
        Assert.AreEqual("4655", editor.OctalText);
        editor.GroupWrite = true;
        Assert.AreEqual("4675", editor.OctalText);
        editor.OtherStickyBit = true;
        Assert.AreEqual("5675", editor.OctalText);
    }

    [DataTestMethod]
    [DataRow("475")]
    [DataRow("8999")]
    [DataRow("7778")]
    [DataRow("-755")]
    [DataRow(" 755")]
    [DataRow("")]
    public void InvalidOctal_KeepsModeAndDisablesApply(string value)
    {
        var initial = (UnixFileMode)Convert.ToInt32("0644", 8);
        var editor = new PermissionEditorViewModel(
            initial,
            canEdit: true);

        editor.OctalText = value;

        Assert.AreEqual(initial, editor.Mode);
        Assert.IsFalse(editor.IsOctalValid);
        Assert.IsTrue(editor.HasChanges);
        Assert.IsFalse(editor.CanApply);
        Assert.IsNotNull(editor.ErrorMessage);
    }

    [DataTestMethod]
    [DataRow("0000")]
    [DataRow("4755")]
    [DataRow("2755")]
    [DataRow("1755")]
    public void ValidFourDigitOctal_EnablesApplyWhenChanged(string value)
    {
        var editor = new PermissionEditorViewModel(
            (UnixFileMode)Convert.ToInt32("0644", 8),
            canEdit: true);

        editor.OctalText = value;

        Assert.IsTrue(editor.IsOctalValid);
        Assert.AreEqual(
            (UnixFileMode)Convert.ToInt32(value, 8),
            editor.Mode);
        Assert.AreEqual(
            value != "0644",
            editor.CanApply);
        Assert.IsNull(editor.ErrorMessage);
    }

    [TestMethod]
    public void ReadOnlyEditor_RejectsEveryChange()
    {
        var editor = new PermissionEditorViewModel(
            (UnixFileMode)Convert.ToInt32("0644", 8),
            canEdit: false);

        editor.OwnerExecute = true;
        editor.OctalText = "0755";

        Assert.AreEqual("0644", editor.OctalText);
        Assert.AreEqual(
            (UnixFileMode)Convert.ToInt32("0644", 8),
            editor.Mode);
        Assert.IsFalse(editor.IsInputEnabled);
        Assert.IsTrue(editor.IsOctalReadOnly);
        Assert.IsFalse(editor.HasChanges);
        Assert.IsFalse(editor.CanApply);
        Assert.IsNull(editor.ErrorMessage);
    }

    [TestMethod]
    public void MarkSaved_ResetsDirtyStateAndError()
    {
        var editor = new PermissionEditorViewModel(
            (UnixFileMode)Convert.ToInt32("0644", 8),
            canEdit: true);
        editor.OwnerExecute = true;
        editor.SetSaving(true);
        editor.SetSaving(false);
        editor.SetError("failed");

        editor.MarkSaved((UnixFileMode)Convert.ToInt32("0744", 8));

        Assert.AreEqual("0744", editor.OctalText);
        Assert.IsFalse(editor.HasChanges);
        Assert.IsFalse(editor.CanApply);
        Assert.IsNull(editor.ErrorMessage);
        Assert.IsFalse(editor.IsSaving);
    }

    [TestMethod]
    public void LockEditing_RejectsFurtherChangesAndApply()
    {
        var editor = new PermissionEditorViewModel(
            (UnixFileMode)Convert.ToInt32("0644", 8),
            canEdit: true);
        editor.OwnerExecute = true;

        editor.LockEditing();

        Assert.IsFalse(editor.IsInputEnabled);
        Assert.IsTrue(editor.IsOctalReadOnly);
        Assert.IsFalse(editor.CanApply);

        editor.OwnerExecute = false;
        editor.OctalText = "0600";

        Assert.IsTrue(editor.OwnerExecute);
        Assert.AreEqual("0744", editor.OctalText);
        Assert.AreEqual(
            (UnixFileMode)Convert.ToInt32("0744", 8),
            editor.Mode);

        editor.MarkSaved(
            (UnixFileMode)Convert.ToInt32("0744", 8));

        Assert.IsFalse(editor.IsInputEnabled);
        Assert.IsFalse(editor.CanApply);
    }
}
