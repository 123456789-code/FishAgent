using System.Security.Cryptography;
using System.Text.Json;

namespace FishAgent;

// 保存事件处理阶段、回复内容和投递进度，供重启恢复。
internal sealed record Entry(
	Observation Event,
	string Phase,
	Decision? Result = null,
	DateTimeOffset Arrived = default,
	string[]? Members = null,
	int Sent = 0,
	Address? Target = null,
	DateTimeOffset? RetryAt = null,
	bool ShareReserved = false,
	string? Fault = null,
	string? Generated = null
) {
	// 按原日志格式对模块、会话和事件编号取哈希，供队列去重及回执查询共用。
	internal static string KeyFor(Address source, string id) {
		var identity = JsonSerializer.SerializeToUtf8Bytes(new[] { source.Module, source.Conversation, id });
		return Convert.ToHexString(SHA256.HashData(identity));
	}
}
