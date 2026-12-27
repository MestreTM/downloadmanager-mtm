using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;

namespace Mdm.App;

/// <summary>Texto traduzido no XAML: {l:T 'Texto em português'}.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider services) => T(text);
}

/// <summary>Texto com **trechos em negrito**, que cada idioma coloca onde precisar.</summary>
public static class Rich
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached("Text", typeof(string), typeof(Rich), new PropertyMetadata(null, OnText));
    public static string GetText(DependencyObject o) => (string)o.GetValue(TextProperty);
    public static void SetText(DependencyObject o, string value) => o.SetValue(TextProperty, value);

    private static void OnText(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        var inlines = ((TextBlock)o).Inlines;
        inlines.Clear();
        var parts = ((string)e.NewValue).Split("**");
        for (var i = 0; i < parts.Length; i++) inlines.Add(i % 2 == 1 ? new Bold(new Run(parts[i])) : new Run(parts[i]));
    }
}
