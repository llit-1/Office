using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Routing;
using Office.Server.Controllers;
using Xunit;

namespace Office.Server.Tests;

public class OrderViewRoleTests
{
    private const string View = "Order_view";

    private static string[] Roles(MemberInfo member) =>
        member.GetCustomAttributes<AuthorizeAttribute>().SelectMany(x => x.Roles?.Split(',') ?? []).ToArray();

    [Fact]
    public void ViewRoleOnlyReadsOrders()
    {
        Assert.Contains(View, Roles(typeof(OrderController)));

        var open = typeof(OrderController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(x => x.GetCustomAttributes<HttpMethodAttribute>().Any())
            .Where(x => Roles(x) is var roles && (roles.Length == 0 || roles.Contains(View)))
            .Select(x => x.Name)
            .Order();

        Assert.Equal(["GetOrderItems", "GetOrders", "GetRules"], open);
    }
}
