namespace OhMyHyperConnect.Core.Cloud;

public sealed record CloudTodoStep(string Text, bool Completed);

public sealed record CloudTodo(bool Completed, DateTimeOffset? RemindAt, DateTimeOffset? CompletedAt,
    IReadOnlyList<CloudTodoStep> Steps);

/// <summary>按同步游标合并所有变更后才向界面发布，后续页可能撤销前页的记录。</summary>
public interface ICloudTodos
{
    Task<CloudServicePage> ListTodosAsync(CancellationToken cancellationToken);
}
