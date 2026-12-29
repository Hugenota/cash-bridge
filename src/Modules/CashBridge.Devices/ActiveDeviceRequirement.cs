using CashBridge.Devices.Contracts;
using CashBridge.Participants.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace CashBridge.Devices;

/// <summary>Asks the database, because a token stays valid for some minutes after the device or its operator was suspended.</summary>
internal sealed class ActiveDeviceRequirement : IAuthorizationRequirement
{
    internal sealed class Handler(IDeviceDirectory devices) : AuthorizationHandler<ActiveDeviceRequirement>
    {
        protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ActiveDeviceRequirement requirement)
        {
            var aborted = (context.Resource as HttpContext)?.RequestAborted ?? CancellationToken.None;
            if (context.User.HasClaim(claim => claim.Type == DeviceClaims.DeviceId)
                && await devices.FindAsync(context.User.GetDeviceId(), aborted) is { IsActive: true })
            {
                context.Succeed(requirement);
            }
        }
    }
}
