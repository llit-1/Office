using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Office.Server.DbContexts.RKNETDB.Models;

/// <summary>Строка заказа старого портала. Таблица общая с ним, схему не меняем.</summary>
[Table("FranchOrders")]
public class FranchOrder
{
    [Key]
    public int Id { get; set; }
    public int? OrderNumber { get; set; }
    public string? OrderName { get; set; }
    public string? TTName { get; set; }
    public int? TTCode { get; set; }
    public int? TTOBD { get; set; }
    public string? Article { get; set; }
    public string? SKU { get; set; }
    public double? minCount { get; set; }
    public double? Count { get; set; }
    public string? maxTime { get; set; }

    [Column(TypeName = "datetime")]
    public DateTime? FormingDateTime { get; set; }

    public string? minDeliveryDate { get; set; }

    [Column(TypeName = "date")]
    public DateTime? DeliveryDate { get; set; }

    public int? UserID { get; set; }
    public string? UserName { get; set; }
    public int? OrderTypeId { get; set; }
    public string? OrderTypeName { get; set; }

    [Column(TypeName = "money")]
    public decimal? LastPrice { get; set; }
}
