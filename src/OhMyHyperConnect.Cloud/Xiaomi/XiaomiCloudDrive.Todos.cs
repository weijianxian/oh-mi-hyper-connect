// 独立实现。待办字段与同步游标参考 xiaomi-interconnect da220f1，使用小米云笔记网页版的数据格式。
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudTodos
{
    private enum TodoRestriction { Hidden, Verification, Integrity, Invalid }

    public Task<CloudServicePage> ListTodosAsync(CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            const int pageLimit = 200;
            const int maxPages = 100;
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            var visible = new Dictionary<string, CloudServiceItem>(StringComparer.Ordinal);
            var restricted = new Dictionary<string, TodoRestriction>(StringComparer.Ordinal);
            var remainingCharacters = 8 * 1024 * 1024;
            var remainingSteps = 100_000;
            string? cursor = null;
            for (var index = 0; index < maxPages; ++index)
            {
                var path = FormattableString.Invariant($"/todo/v1/user/records?limit={pageLimit}&ts={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
                if (cursor != null) path += "&syncToken=" + Uri.EscapeDataString(cursor);
                var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
                var records = Property(data, "records", JsonValueKind.Array);
                if (records.GetArrayLength() > pageLimit) throw InvalidResponse();
                foreach (var record in records.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (record.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                    VerifyServiceOwner(record);
                    var id = Required(record, "id");
                    if (id.Length > 256 || id.Any(char.IsControl)) throw InvalidResponse();
                    // 这里是同步变更流，后页可能删除、隐藏或更新前页的同一条待办。
                    visible.Remove(id);
                    restricted.Remove(id);
                    if (IsRemoved(record)) continue;
                    CloudServiceItem? item;
                    try { item = ParseTodo(id, record, token); }
                    catch (Exception error) when (error is CloudVerificationRequiredException or
                        CloudContentIntegrityException or CloudEncryptionException { IsRoot: false } or InvalidDataException)
                    {
                        restricted[id] = error switch
                        {
                            CloudVerificationRequiredException => TodoRestriction.Verification,
                            CloudContentIntegrityException => TodoRestriction.Integrity,
                            CloudEncryptionException => TodoRestriction.Hidden,
                            _ => TodoRestriction.Invalid
                        };
                        continue;
                    }
                    if (item == null)
                    {
                        restricted[id] = TodoRestriction.Hidden;
                        continue;
                    }
                    remainingCharacters -= item.Name.Length + item.Todo!.Steps.Sum(step => step.Text.Length);
                    remainingSteps -= item.Todo.Steps.Count;
                    if (remainingCharacters < 0 || remainingSteps < 0) throw IncompleteList();
                    visible[id] = item;
                }

                if (!TodoFlag(data, "hasMore"))
                {
                    var items = visible.Values.OrderBy(item => item.Todo!.Completed)
                        .ThenByDescending(item => item.Modified).ToArray();
                    var invalid = restricted.Values.Count(value => value == TodoRestriction.Invalid);
                    return new CloudServicePage(items, ProtectedCount: restricted.Count - invalid)
                    {
                        InvalidCount = invalid,
                        RequiresVerification = restricted.ContainsValue(TodoRestriction.Verification),
                        HasIntegrityFailure = restricted.ContainsValue(TodoRestriction.Integrity)
                    };
                }

                if (!data.TryGetProperty("syncToken", out var next) || next.ValueKind is not
                    (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Object)) throw IncompleteList();
                // 网页接口要求完整 JSON，包括对象外层和字符串引号。
                cursor = JsonSerializer.Serialize(next);
                if (cursor is "{}" or "\"\"" || cursor.Length > 4096 || !cursors.Add(cursor))
                    throw IncompleteList();
            }
            throw IncompleteList();
        }, cancellationToken);

    private CloudServiceItem? ParseTodo(string id, JsonElement record, CancellationToken token)
    {
        if (PrivateFlag(record, "hideType") || !CheckServiceAccess(record, skipRestricted: true)) return null;
        var content = Property(record, "contentJson", JsonValueKind.Object);
        var nested = content.TryGetProperty("entity", out var entity);
        if (!nested) entity = content;
        if (entity.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        if (nested && (IsRemoved(content) || PrivateFlag(content, "hideType") ||
            !CheckServiceAccess(content, skipRestricted: true))) return null;
        if (IsRemoved(entity) || PrivateFlag(entity, "hideType") ||
            !CheckServiceAccess(entity, skipRestricted: true, allowRecordEnvelope: true)) return null;

        using var key = HasRecordEnvelope(entity) ? OpenRecord(CloudService.Todos, entity) : null;
        var raw = ReadText("content");
        var plain = ReadText("plainText");
        var steps = new List<CloudTodoStep>();
        var title = plain.Length == 0 ? raw : plain;
        if (Field(entity, "listType") == "1" && raw.Length != 0)
        {
            try
            {
                var group = JsonElement.Parse(raw, new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
                if (group.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                title = Field(group, "title") ?? "";
                var children = Property(group, "subTodoEntities", JsonValueKind.Array);
                if (children.GetArrayLength() > 1000) throw InvalidResponse();
                foreach (var child in children.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (child.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                    if (IsRemoved(child) || PrivateFlag(child, "hideType") ||
                        !CheckServiceAccess(child, skipRestricted: true)) continue;
                    if (Field(child, "content") is { Length: > 0 } name)
                        steps.Add(new CloudTodoStep(name, TodoFlag(child, "isFinish")));
                }
            }
            catch (JsonException) { throw InvalidResponse(); }
        }
        if (string.IsNullOrWhiteSpace(title))
            title = steps.Count > 0 ? "待办清单" : Field(entity, "inputType") == "1" ? "语音待办" : "无标题待办";
        return new CloudServiceItem(id, title, ServiceTime(entity, "lastModifiedTime", "createTime"))
        {
            IsProtected = key != null,
            Todo = new CloudTodo(TodoFlag(entity, "isFinish"), TodoTime(entity, "remindTime"),
                TodoTime(entity, "markFinishTime"), steps.AsReadOnly())
        };

        string ReadText(string name)
        {
            var value = Field(entity, name) ?? "";
            return key != null && value.Length > 0 ? key.DecryptText(value) : value;
        }
    }

    private static DateTimeOffset? TodoTime(JsonElement item, string name) =>
        Field(item, name) is null or "" or "0" or "-1" ? null : ServiceTime(item, name);

    private static bool TodoFlag(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Null => false,
            _ => Field(item, name) switch
            {
                "1" or "true" => true,
                "0" or "false" => false,
                _ => throw InvalidResponse()
            }
        };
    }
}
