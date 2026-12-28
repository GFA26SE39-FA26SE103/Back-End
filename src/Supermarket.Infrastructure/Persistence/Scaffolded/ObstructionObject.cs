namespace Supermarket.Infrastructure.Persistence.Scaffolded;

public partial class ObstructionObject
{
    public Guid ObstructionObjectId { get; set; }

    public string Name { get; set; } = null!;

    public string Prompt { get; set; } = null!;

    public string Status { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
