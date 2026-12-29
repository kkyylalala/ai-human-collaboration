using System.Windows;
using System.Windows.Controls;
using AI.HumanCollaboration.Wpf.ViewModels;

namespace AI.HumanCollaboration.Wpf.Converters;

public sealed class InteractionFieldTemplateSelector : DataTemplateSelector
{
    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is not InteractionFieldViewModel field || container is not FrameworkElement element)
        {
            return null;
        }

        var key = field.IsSelect ? "FormSelectTemplate" : field.IsMultipleChoice ? "FormMultiTemplate" : "FormTextTemplate";
        return element.FindResource(key) as DataTemplate;
    }
}
