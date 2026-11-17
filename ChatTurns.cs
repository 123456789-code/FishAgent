using System.Text.Json;

namespace FishAgent;

// 识别 QQ 聊天事件并整理同一回合的输入和输出。
internal static class ChatTurns {
	// 判断事件是否为可回复的 QQ 聊天消息。
	internal static bool IsChat(Observation item) => item.Source.Module == "napcat" && item.Source == item.ReplyTo &&
		!item.Id.StartsWith("outgoing:") && item.Payload.TryGetProperty("message", out var parts) && parts.ValueKind == JsonValueKind.Array;

	// 按顺序拼接消息中的文本段。
	internal static string Text(Observation item) => string.Concat(item.Payload.GetProperty("message").EnumerateArray()
		.Where(part => part.TryGetProperty("type", out var type) && type.GetString() == "text")
		.Select(part => part.GetProperty("data").GetProperty("text").GetString()));

	// 识别以斜杠开头的聊天指令。
	internal static bool IsCommand(Observation item) => IsChat(item) && Text(item).TrimStart().StartsWith('/');

	// 合并同一批消息，保留各自的事件编号和原始载荷。
	internal static Observation Combine(IReadOnlyList<Observation> events) {
		var first = events[0];
		if (events.Count == 1) return first;
		var segments = events.SelectMany(item => item.Payload.GetProperty("message").EnumerateArray()).ToArray();
		var messages = events.Select(item => new { item.Id, item.Time, item.Permission, item.Principal, sender = item.Payload.TryGetProperty("user_id", out var sender) ? sender.ToString() : "", item.Payload }).ToArray();
		return first with { Payload = JsonSerializer.SerializeToElement(new { messages, message = segments }) };
	}

	// 按分条标记拆分回复，最多生成三个消息气泡。
	internal static string[] Bubbles(string? text) {
		if (string.IsNullOrWhiteSpace(text) || text == "[[SILENT]]") return [];
		var pieces = text.ReplaceLineEndings("\n").Split("\n[[NEXT]]\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		return pieces.Length <= 3 ? pieces : [pieces[0], pieces[1], string.Join("\n",pieces.Skip(2))];
	}
}

