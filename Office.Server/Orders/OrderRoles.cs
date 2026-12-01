namespace Office.Server.Orders;

/// <summary>Роли раздела «Заказы ТТ».</summary>
public static class OrderRoles
{
    /// <summary>Может всё, включая настройки и правку заказа после закрытия приёма.</summary>
    public const string Admin = "OrdersTTAdmin";
    /// <summary>Заказывает любые позиции.</summary>
    public const string AllItems = "Order_man";
    /// <summary>Заказывает только позиции с AvaliableForNative = 1.</summary>
    public const string NativeItems = "Order_woman";
    /// <summary>Только смотрит заказы.</summary>
    public const string View = "Order_view";

    /// <summary>Кто оформляет и меняет заказы.</summary>
    public const string Editors = Admin + "," + AllItems + "," + NativeItems;
    public const string Section = Editors + "," + View;
}
