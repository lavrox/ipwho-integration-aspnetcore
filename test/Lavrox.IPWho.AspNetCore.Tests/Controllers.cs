using Lavrox.IPWho.AspNetCore;
using Microsoft.AspNetCore.Mvc;

namespace Lavrox.IPWho.AspNetCore.Tests;

[Route("mvc")]
[BlockCountries("DE")]
public class GuardedController : ControllerBase
{
    [HttpGet]
    public string Index() => "SECRET";

    [HttpGet("{id}")]
    public string One(string id) => "SECRET";
}

[BlockCountries("DE")]
public abstract class GuardedBaseController : ControllerBase
{
}

[BlockCountries("FR")]
public class InheritingController : GuardedBaseController
{
    [HttpGet("/mvc-inherited")]
    public string Index() => "SECRET";
}

public class OpenController : ControllerBase
{
    [HttpGet("/mvc-open")]
    public string Index() => "SECRET";

    [HttpGet("/mvc-action")]
    [BlockCountries("DE")]
    public string Action() => "SECRET";

    [HttpGet("/mvc-allow")]
    [AllowCountries("AU")]
    public string Allowed() => "SECRET";
}

[Area("admin")]
[BlockCountries("DE")]
public class PanelController : ControllerBase
{
    public string Index() => "SECRET";
}
