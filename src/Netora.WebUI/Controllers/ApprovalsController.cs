using Microsoft.AspNetCore.Mvc;
using Netora.Application.Approvals;
using Netora.Application.Common;
using Netora.Application.Pppoe;
using Netora.WebUI.Models;
using Netora.WebUI.Services;

namespace Netora.WebUI.Controllers;

/// <summary>Pending Approvals list and Approval Details (08.02). The API enforces who may see and decide.</summary>
public class ApprovalsController(INetoraApiClient apiClient) : Controller
{
    [HttpGet("/approvals")]
    public async Task<IActionResult> Index(string? status, string? search, int page = 1, int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        status = ApprovalListQuery.Statuses.Contains(status) ? status! : "pending";
        if (!ApprovalListQuery.AllowedPageSizes.Contains(pageSize)) pageSize = 10;
        search = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        var result = await apiClient.GetApprovalsAsync(new ApprovalListQuery(status, null, search, Math.Max(1, page), pageSize), cancellationToken);
        return View(new ApprovalListViewModel
        {
            Status = status,
            Search = search,
            PageSize = pageSize,
            IsManager = User.IsInRole("Manager"),
            Data = result.Success ? result.Data : null,
            ErrorMessage = result.Success ? null : "Approval requests could not be loaded. The Web API is unavailable; try again in a moment.",
        });
    }

    [HttpGet("/approvals/{id:long}")]
    public async Task<IActionResult> Details(long id, CancellationToken cancellationToken)
    {
        var result = await apiClient.GetApprovalAsync(id, cancellationToken);
        if (result.Data is null)
        {
            if (result.Error?.Code == "not_found") return NotFoundPage();
            TempData[CustomersController.ErrorKey] = "The request could not be loaded. " + Message(result.Error);
            return Redirect("/approvals");
        }
        return View(new ApprovalDetailViewModel { Detail = result.Data, IsManager = User.IsInRole("Manager") });
    }

    [HttpPost("/approvals/{id:long}/decision")]
    public async Task<IActionResult> Decide(long id, bool approve, string? note,
        [Bind(Prefix = "creation")] CreatePppoeApprovalInput? creation, CancellationToken cancellationToken)
    {
        var settings = approve && creation?.ConcurrencyStamp is not null ? creation : null;
        if (settings is not null && !ModelState.IsValid)
            return await CreationErrorAsync(id, settings, note, "Check the profile and NAP box values.", cancellationToken);

        var result = await apiClient.DecideApprovalAsync(id, new DecidePppoeRequest(approve, note, settings), cancellationToken);
        if (result.Error?.Code == "not_found") return NotFoundPage();
        if (result.Success && result.Data is { } r)
        {
            TempData[CustomersController.ToastKey] = r.Status == "Approved"
                ? r.ProvisioningStatus switch
                {
                    "Succeeded" => $"{ApprovalRequestId(r.Id)} approved and sent to the router.",
                    "Superseded" => $"{ApprovalRequestId(r.Id)} was superseded by a later account change.",
                    "Failed" => $"{ApprovalRequestId(r.Id)} approved and saved, but the router change failed. See Router below and use Retry.",
                    _ => $"{ApprovalRequestId(r.Id)} approved. The change is saved; it is not sent to the router yet.",
                }
                : $"{ApprovalRequestId(r.Id)} rejected. Nothing was changed.";
        }
        else
        {
            if (settings is not null && result.Error?.Code is "validation_failed" or "concurrency_conflict")
            {
                var error = result.Error.Details is { Count: > 0 } details
                    ? string.Join(" ", details.Values.SelectMany(messages => messages)) : Message(result.Error);
                return await CreationErrorAsync(id, settings, note, error, cancellationToken);
            }
            TempData[CustomersController.ErrorKey] = "The decision was not saved. " + Message(result.Error);
        }
        return Redirect($"/approvals/{id}");
    }

    private async Task<IActionResult> CreationErrorAsync(long id, CreatePppoeApprovalInput input,
        string? note, string message, CancellationToken cancellationToken)
    {
        var current = await apiClient.GetApprovalAsync(id, cancellationToken);
        if (current.Data is { Creation: { } options } detail)
            return View("Details", new ApprovalDetailViewModel
            {
                Detail = detail,
                IsManager = User.IsInRole("Manager"),
                PostedCreation = options.ConcurrencyStamp == input.ConcurrencyStamp ? input with { NewPassword = null } : null,
                DecisionNote = note,
                CreationError = message,
            });

        TempData[CustomersController.ErrorKey] = message;
        return Redirect($"/approvals/{id}");
    }

    [HttpPost("/approvals/{id:long}/retry")]
    public async Task<IActionResult> Retry(long id, CancellationToken cancellationToken, [FromForm] bool recreateMissing = false)
    {
        var result = await apiClient.RetryApprovalAsync(id, cancellationToken, recreateMissing);
        if (result.Error?.Code == "not_found") return NotFoundPage();
        if (result.Success && result.Data is { } r)
        {
            if (r.Status == "Succeeded") TempData[CustomersController.ToastKey] = $"{ApprovalRequestId(id)} completed on the router (attempt {r.Attempts}).";
            else if (r.Status == "Superseded") TempData[CustomersController.ToastKey] = $"{ApprovalRequestId(id)} was superseded by a later account change.";
            else TempData[CustomersController.ErrorKey] = $"{ApprovalRequestId(id)} failed on the router again (attempt {r.Attempts}): {r.Error}";
        }
        else
        {
            TempData[CustomersController.ErrorKey] = "Nothing was sent. " + Message(result.Error);
        }
        return Redirect($"/approvals/{id}");
    }

    private static string ApprovalRequestId(long id) => Domain.Approvals.ApprovalRequest.DisplayId(id);

    private static string Message(ApiError? error) => error?.Code switch
    {
        "api_unreachable" => "The Web API is unavailable; try again in a moment.",
        "forbidden" => "Only Managers can approve or reject requests.",
        _ => error?.Message ?? "Unexpected error.",
    };

    private ViewResult NotFoundPage()
    {
        Response.StatusCode = StatusCodes.Status404NotFound;
        return View("NotFound");
    }
}
