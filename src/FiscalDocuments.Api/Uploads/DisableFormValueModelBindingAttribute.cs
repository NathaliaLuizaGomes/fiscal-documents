using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace FiscalDocuments.Api.Uploads;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class DisableFormValueModelBindingAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var factoriesToRemove = context.ValueProviderFactories
            .OfType<IValueProviderFactory>()
            .Where(factory => factory is FormValueProviderFactory
                or FormFileValueProviderFactory
                or JQueryFormValueProviderFactory)
            .ToArray();

        foreach (var factory in factoriesToRemove)
        {
            context.ValueProviderFactories.Remove(factory);
        }
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
