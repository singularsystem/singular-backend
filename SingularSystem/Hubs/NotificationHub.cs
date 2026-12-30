using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace SingularSystem.Hubs
{
    [Authorize]
    public class NotificationHub : Hub
    {
    }
}
