namespace GUtv_backend_dotnet.Models;

// Public setters allow Hot Chocolate to project just the selected fields into SQL.
public class EquipmentCatalogEntry
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public EqCategory Category { get; set; }
    public EqAccess Access { get; set; }
    public string AttributesJson { get; set; } = "{}";
    public int ItemsCount { get; set; }
}
