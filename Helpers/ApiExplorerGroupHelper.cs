using Microsoft.AspNetCore.Mvc.ApplicationModels;

namespace YuYou.Gateway.Helpers;

/// <summary>
/// Puts every controller in one documentation group, so no controller carries
/// [ApiExplorerSettings(GroupName = ...)] and the API publishes exactly one
/// Swagger document. Adding a second group is a change here, not in every class.
/// </summary>
public sealed class ApiExplorerGroupHelper(string groupName) : IControllerModelConvention
{
    public void Apply(ControllerModel controller) => controller.ApiExplorer.GroupName = groupName;
}
