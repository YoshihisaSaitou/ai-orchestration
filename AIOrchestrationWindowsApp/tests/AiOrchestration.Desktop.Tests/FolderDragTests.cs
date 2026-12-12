using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Presentation;

namespace AiOrchestration.Desktop.Tests;

public sealed class FolderDragTests
{
    private static readonly ChatFolderItemViewModel Parent = new("root", "調査", 0, 1);
    private static readonly ChatFolderItemViewModel Child = new("child", "資料A", 0, 1, "root", "調査 › 資料A");
    private static readonly ChatFolderItemViewModel Nested = new("nested", "図面", 0, 1, "child");
    private static readonly ChatFolderItemViewModel Other = new("other", "進行中", 0, 1);
    private static readonly ChatFolderItemViewModel[] Folders = [Parent, Child, Nested, Other];
    private static readonly ChatSidebarItem Root = new("案件", "project");
    private static readonly ChatHistoryItemV1 Chat = new("chat", "仕様", "案件", "資料A", "project", "child");
    private static ChatSidebarItem Target(ChatFolderItemViewModel folder) => new(folder.Name, "project", folder);

    [Fact]
    public void FolderCanMoveToProjectRootOrAnotherParentButNeverToItselfOrItsDescendants()
    {
        var drag = new FolderDrag("project", Folders, Child, []);
        Assert.Equal("資料A", drag.Label);
        Assert.Equal(ChatFolderItemViewModel.Unfiled, drag.Evaluate(Root).Destination);
        Assert.Equal(Other, drag.Evaluate(Target(Other)).Destination);
        Assert.Null(drag.Evaluate(Target(Parent)).Destination);
        Assert.True(drag.Evaluate(Target(Parent)).CanExpand);
        Assert.False(drag.Evaluate(Target(Child)).CanExpand);
        Assert.Null(drag.Evaluate(Target(Child)).Destination);
        Assert.Null(drag.Evaluate(Target(Nested)).Destination);
        Assert.Null(drag.Evaluate(new("別案件", "other")).Destination);
        Assert.Null(drag.Evaluate(null).Destination);
    }

    [Fact]
    public void ConflictPreviewUsesTheSameParentAndAsciiCaseRuleAsStorage()
    {
        var duplicate = new ChatFolderItemViewModel("dup", "資料a", 0, 1, "other");
        var drag = new FolderDrag("project", [.. Folders, duplicate], Child, []);
        var conflict = drag.Evaluate(Target(Other));
        Assert.Null(conflict.Destination);
        Assert.Contains("同じ名前", conflict.Message);
        Assert.True(conflict.CanExpand);
        Assert.NotNull(drag.Evaluate(Root).Destination);
    }

    [Fact]
    public void SelectedChatsCanMoveTogetherOnlyWithinTheirOwnProject()
    {
        var unfiled = Chat with { Id = "second", FolderId = null };
        var drag = new FolderDrag("project", Folders, null, [Chat, unfiled]);
        Assert.Equal("チャット 2件", drag.Label);
        Assert.Equal(Child, drag.Evaluate(Target(Child)).Destination);
        Assert.Contains(Child.Path, drag.Evaluate(Target(Child)).Message);
        Assert.Equal(ChatFolderItemViewModel.Unfiled, drag.Evaluate(Root).Destination);
        Assert.Null(drag.Evaluate(new("仕様", "project", chat: Chat)).Destination);
        var mixed = new FolderDrag("project", Folders, null, [Chat, unfiled with { ProjectId = "foreign" }]);
        Assert.Null(mixed.Evaluate(Root).Destination);
        Assert.Null(mixed.Evaluate(Target(Other)).Destination);
    }

    [Fact]
    public void AChatAlreadyAtTheTargetDoesNotTriggerAnotherWrite()
    {
        var drag = new FolderDrag("project", Folders, null, [Chat]);
        Assert.Equal("仕様", drag.Label);
        Assert.Null(drag.Evaluate(Target(Child)).Destination);
        Assert.True(drag.Evaluate(Target(Child)).CanExpand);
        Assert.Null(drag.Evaluate(Target(Other with { Id = "removed" })).Destination);
        Assert.Equal(Parent, drag.Evaluate(Target(Parent)).Destination);
    }
}
