using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using SyncBoard.MVC.Models;
using SyncBoard.MVC.ViewModels;

namespace SyncBoard.MVC.Controllers;

public class HomeController : Controller
{
    public IActionResult Index() => View(new HomeViewModel());

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error() => View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
}
