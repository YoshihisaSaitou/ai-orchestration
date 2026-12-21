using AiOrchestration.Domain.Common;
using AiOrchestration.Domain.Conversations;

namespace AiOrchestration.Domain.Tests;

public sealed class ConversationTests
{
    [Fact]
    public void ChatFolderNormalizesNameAndAdvancesVersionOnUpdate()
    {
        var created = DateTimeOffset.Parse("2026-08-24T00:00:00Z");
        var folder = ChatFolder.Create("cfd_test", "prj_test", "  Research  ", 3, created);

        folder.Update(" Sources ", 1, created.AddMinutes(1));

        Assert.Equal("Sources", folder.Name);
        Assert.Equal(1, folder.SortOrder);
        Assert.Equal(1, folder.Version);
    }

    private static readonly DateTimeOffset Now = new(2026, 8, 24, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void EditingMessageCreatesBranchAndPreservesSourceHistory()
    {
        var chat = CreateChat();
        var first = chat.AddMessage("msg_1", MessageRole.User, "first", "internal", [], Now.AddMinutes(1));
        var original = chat.AddMessage("msg_2", MessageRole.Assistant, "original", "internal", [], Now.AddMinutes(2));

        var edit = chat.EditMessage("msg_2", "cbr_edit", "msg_3", "replacement", [], Now.AddMinutes(3));

        Assert.Equal("original", chat.Messages.Single(item => item.Id == original.Id).PublicContent);
        Assert.Equal("msg_2", chat.Messages.Single(item => item.Id == edit.ReplacementMessageId).ReplacesMessageId);
        Assert.Equal([first.Id, "msg_3"], chat.GetConversation(edit.BranchId).Select(item => item.Id));
        Assert.Equal([first.Id, original.Id], chat.GetConversation("cbr_initial").Select(item => item.Id));
    }

    [Fact]
    public void RegenerationBranchUsesContextBeforeSelectedMessage()
    {
        var chat = CreateChat();
        chat.AddMessage("msg_1", MessageRole.User, "question", "internal", [], Now.AddMinutes(1));
        chat.AddMessage("msg_2", MessageRole.Assistant, "answer", "internal", [], Now.AddMinutes(2));

        var branchId = chat.RegenerateFrom("msg_2", "cbr_regenerate", Now.AddMinutes(3));

        Assert.Equal(["msg_1"], chat.GetConversation(branchId).Select(item => item.Id));
        Assert.Equal(2, chat.Messages.Count);
    }

    [Theory]
    [InlineData("msg_q")]
    [InlineData("msg_a")]
    public void RegenerationRetainsSelectedQuestionOnceEvenOnRepeat(string target)
    {
        var chat = CreateChat();
        chat.AddMessage("msg_q", MessageRole.User, "question", "internal", [], Now);
        chat.AddMessage("msg_a", MessageRole.Assistant, "first answer", "internal", [], Now.AddSeconds(1));
        chat.AddMessage("msg_later", MessageRole.User, "later", "internal", [], Now.AddSeconds(2));
        var branch = chat.RegenerateFrom(target, "cbr_retry", Now.AddSeconds(3));
        Assert.Equal("msg_q", Assert.Single(chat.GetConversation(branch)).Id);
        var answer = chat.AddMessage("msg_retry", MessageRole.Assistant, "new", "internal", [], Now.AddSeconds(4));
        Assert.Equal("msg_q", answer.ParentMessageId);
        var next = chat.RegenerateFrom(answer.Id, "cbr_repeat", Now.AddSeconds(5));
        Assert.Equal("msg_q", Assert.Single(chat.GetConversation(next)).Id);
        Assert.Equal(["msg_q", "msg_a", "msg_later"], chat.GetConversation("cbr_initial").Select(m => m.Id));
    }

    [Fact]
    public void RegenerationCannotSubstituteAnEarlierQuestionForAMissingOne()
    {
        var chat = CreateChat();
        chat.AddMessage("msg_q", MessageRole.User, "unrelated", "internal", [], Now);
        chat.AddMessage("msg_a", MessageRole.Assistant, "first", "internal", [], Now.AddSeconds(1));
        chat.AddMessage("msg_orphan", MessageRole.Assistant, "orphan", "internal", [], Now.AddSeconds(2));
        var version = chat.Version;
        var error = Assert.Throws<DomainException>(() => chat.RegenerateFrom("msg_orphan", "cbr_retry", Now.AddSeconds(3)));
        Assert.Equal("REGENERATION_QUESTION_MISSING", error.Code);
        Assert.Equal(version, chat.Version);
        Assert.Single(chat.Branches);
    }

    [Fact]
    public void SystemPromptVersionsAreAppendOnlyAndMonotonic()
    {
        var chat = CreateChat();

        var first = chat.AddSystemPrompt("spv_1", "art_1", "sha256:first", Now.AddMinutes(1));
        var second = chat.AddSystemPrompt("spv_2", "art_2", "sha256:second", Now.AddMinutes(2));

        Assert.Equal(1, first.VersionNumber);
        Assert.Equal(2, second.VersionNumber);
        Assert.Equal("sha256:first", chat.SystemPrompts[0].ContentHash);
        Assert.Equal(second.Id, chat.CurrentSystemPromptVersionId);
    }

    [Fact]
    public void AnimatedImageMetadataIsRejectedBeforeMessageAppend()
    {
        var chat = CreateChat();
        var attachment = new ImageAttachmentReference(
            "att_1", "art_1", "image/webp", 12, 1, 1, 2, "sha256:image");

        var error = Assert.Throws<DomainException>(() =>
            chat.AddMessage("msg_1", MessageRole.User, "image", "internal", [attachment], Now));

        Assert.Equal("IMAGE_METADATA_INVALID", error.Code);
        Assert.Empty(chat.Messages);
    }

    private static ChatConversation CreateChat() =>
        ChatConversation.Create("cht_1", "prj_1", "Chat", "cbr_initial", Now);
}
