// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Windows.Controls;

namespace System.Windows.Documents;

[Collection("Sequential")]
public class TextStoreCompositionTests
{
    /// <summary>An input method starts over the selected text and replaces it, as Microsoft Pinyin does.</summary>
    [Fact]
    public void ACompositionReplacesASelectionWithALineBreakInASingleLineBox() => OwnDispatcherThread.Run(() =>
    {
        const string original = "Item 1\r\nItem 2";
        // Without a laid out view the box keeps nothing to undo.
        ControlTemplate template = new(typeof(TextBox))
        {
            VisualTree = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost"),
        };
        TextBox box = new() { Text = original, Template = template };
        box.Measure(new Size(200, 40));
        box.Arrange(new Rect(0, 0, 200, 40));
        TextEditor editor = box.TextEditor;
        TextStore store = new(editor);

        Update(store, editor, original);
        Assert.Equal(original, box.Text);

        Update(store, editor, "ni");
        Assert.Equal("ni", box.Text);

        for (int i = 0; box.CanUndo && i < 5; i++)
        {
            box.Undo();
        }

        Assert.Equal(original, box.Text);
    });

    private static void Update(TextStore store, TextEditor editor, string text)
    {
        FrameworkTextComposition composition = TextStore.CreateComposition(editor, store);
        composition.SetCompositionPositions(editor.TextContainer.Start, editor.TextContainer.End, text);
        store.UpdateCompositionText(composition);
    }
}
