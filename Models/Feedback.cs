namespace GUtv_backend_dotnet.Models;

public enum FeedbackKind { Problem, Suggestion }
public enum FeedbackStatus { New, InProgress, Closed }

public sealed class Feedback
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid RequestId { get; set; }
    public FeedbackKind Kind { get; set; }
    public string Subject { get; set; } = "";
    public string Message { get; set; } = "";
    public FeedbackStatus Status { get; set; }
    public string? Reply { get; set; }
    public DateTime CreatedAt { get; set; }
    public int Revision { get; set; } = 1;
    public ICollection<FeedbackPhoto> Photos { get; set; } = [];
}

public sealed class FeedbackPhoto
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public Guid RequestId { get; set; }
    public int Position { get; set; }
    public int? FeedbackId { get; set; }
    public Feedback? Feedback { get; set; }
    public string Name { get; set; } = "";
    public byte[] Content { get; set; } = [];
    public DateTime CreatedAt { get; set; }
}

public sealed record FeedbackAuthor(string Name, string Login, UserRole Role, string? AvatarSeed, string? AvatarUrl);
public sealed record FeedbackPhotoInfo(int Id, string Name);
public sealed record FeedbackItem(int Id, FeedbackKind Kind, string Subject, string Message, FeedbackStatus Status,
    string? Reply, DateTime CreatedAt, int Revision, FeedbackAuthor Author, List<FeedbackPhotoInfo> Attachments);
public sealed record FeedbackCounts(int New, int InProgress, int Closed);
public sealed record FeedbackPage(List<FeedbackItem> Items, int? NextCursor, FeedbackCounts? Counts);
