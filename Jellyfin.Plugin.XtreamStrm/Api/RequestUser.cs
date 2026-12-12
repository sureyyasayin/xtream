using System.Globalization;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>Istegi yapan Jellyfin kullanicisi.</summary>
internal static class RequestUser
{
    public static User? Of(ControllerBase controller, IUserManager users)
    {
        var claim = controller.User.FindFirst("Jellyfin-UserId")?.Value;
        if (Guid.TryParse(claim, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty)
        {
            return users.GetUserById(id);
        }

        // API anahtari (yonetici) bir kullaniciya bagli degildir; kullanici adreste verilebilir.
        return Guid.TryParse(controller.Request.Query["userId"], CultureInfo.InvariantCulture, out id) && id != Guid.Empty
            ? users.GetUserById(id)
            : null;
    }
}
