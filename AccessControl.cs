using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;

namespace FishAgent;

// 管理宿主自己的网页登录凭据，独立于控制台身份和 QQ 权限。
internal sealed class AccessControl(string state, string? settingsFile = null) {
	internal sealed record Identity(string Name, int Level);
	private sealed record Account(int Level, byte[] Salt, byte[] Hash, long? Qq = null,long? Group = null);
	private readonly object Gate = new();
	private string AccountsFile => Path.Combine(state,"web-accounts.json");
	private Dictionary<string,Account> Accounts() => File.Exists(AccountsFile)
		? JsonSerializer.Deserialize<Dictionary<string,Account>>(File.ReadAllText(AccountsFile))! : new();
	internal Identity? ResolveQq(string id,bool group=false) {
		if(!long.TryParse(id,out var number) || number<=0) return null;
		lock(Gate) {
			foreach(var (name,account) in Accounts()) if((group?account.Group:account.Qq)==number) return new(name,account.Level);
			return null;
		}
	}
	internal Identity? CurrentIdentity(Identity user) {
		if(user.Name=="@console") return new("@console",1);
		lock(Gate) return Accounts().TryGetValue(user.Name,out var a)?new(user.Name,a.Level):null;
	}

	// root 只能由本机启动器初始化，管理页面可创建或更新普通账号。
	internal void SetAccount(string name,string password,int level,bool bootstrap = false) {
		if(string.IsNullOrEmpty(name) || name.Length>64 || name.EnumerateRunes().Count()>32 ||
			name.EnumerateRunes().Any(r=>!Rune.IsLetterOrDigit(r) && r.Value is not ('_' or '-')))
			throw new ArgumentException("账号名须为 1–32 个字符，可用汉字、字母、数字、下划线或短横线。");
		if(password==null || password.Length is <10 or >256) throw new ArgumentException("密码长度须为 10–256 个字符。");
		if(name=="root" && !bootstrap) throw new ArgumentException("root 是保留账号。");
		if(name=="root" ? level!=0 : level is <1 or >5) throw new ArgumentException("普通账号的权限等级须为 1–5。");
		lock(Gate) {
			var accounts=Accounts();
			if(bootstrap && accounts.ContainsKey("root")) throw new InvalidOperationException("root 已初始化");
			var salt=RandomNumberGenerator.GetBytes(16);
			accounts[name]=new(level,salt,Rfc2898DeriveBytes.Pbkdf2(password,salt,210000,HashAlgorithmName.SHA256,32),accounts.GetValueOrDefault(name)?.Qq,accounts.GetValueOrDefault(name)?.Group);
			Directory.CreateDirectory(state);
			WriteJsonAtomically(AccountsFile,JsonSerializer.Serialize(accounts));
		}
	}

	internal bool HasRoot { get { lock(Gate) return Accounts().ContainsKey("root"); } }

	internal Identity? Authenticate(string name,string password) {
		if(name==null || password==null || password.Length>256) return null;
		lock(Gate) {
			var account=Accounts().GetValueOrDefault(name);
			var hash=Rfc2898DeriveBytes.Pbkdf2(password,account?.Salt??new byte[16],210000,HashAlgorithmName.SHA256,32);
			return account!=null && CryptographicOperations.FixedTimeEquals(hash,account.Hash) ? new(name,account.Level) : null;
		}
	}

	// 额度与用量分开保存，模型每次调用时读取同一份规则。
	internal sealed record Limits(int Level4PerPerson,int Level5PerPerson,int Level5Total);
	internal static Limits ReadLimits(string state) {
		var file=Path.Combine(state,"quota-limits.json");
		return File.Exists(file)?JsonSerializer.Deserialize<Limits>(File.ReadAllText(file))!:new(100,20,200);
	}
	internal void SaveLimits(Limits limits) {
		if(new[]{limits.Level4PerPerson,limits.Level5PerPerson,limits.Level5Total}.Any(n=>n<0 || n>1000000))
			throw new ArgumentException("额度范围为 0–1000000");
		lock(Gate) WriteJsonAtomically(Path.Combine(state,"quota-limits.json"),JsonSerializer.Serialize(limits));
	}

	internal sealed record AccountQuota(int? DailyLimit,bool? Shared);
	internal static Dictionary<string,AccountQuota> ReadQuotas(string state) {
		var file=Path.Combine(state,"account-quotas.json");
		if(!File.Exists(file)) return new();
		using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
		return JsonSerializer.Deserialize<Dictionary<string,AccountQuota>>(stream)!;
	}
	internal object EditableQuotas(Identity actor) {
		lock(Gate) {
			var level=CurrentIdentity(actor)?.Level ?? 5;
			var quotas=ReadQuotas(state);
			return Accounts().Where(p=>level<=1 && p.Value.Level>level).Select(p=>new {
				name=p.Key,level=p.Value.Level,quota=quotas.GetValueOrDefault("web:"+p.Key)
			}).ToArray();
		}
	}
	internal bool SetQuota(Identity actor,string name,AccountQuota quota) {
		lock(Gate) {
			var level=CurrentIdentity(actor)?.Level ?? 5;
			if(level>1 || string.IsNullOrEmpty(name) || !Accounts().TryGetValue(name,out var target) || target.Level<=level) return false;
			if(quota.DailyLimit is <-1 or >1000000) throw new ArgumentException("每日次数应为 0–1000000");
			var rules=ReadQuotas(state);
			if(quota.DailyLimit==null && quota.Shared==null) rules.Remove("web:"+name);
			else rules["web:"+name]=quota;
			WriteJsonAtomically(Path.Combine(state,"account-quotas.json"),JsonSerializer.Serialize(rules));
			return true;
		}
	}

	internal bool SchedulerEnabled => schedulerEnabled;
	private volatile bool schedulerEnabled = settingsFile==null || JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsFile))!.Plugins.Scheduler;
	internal void SetScheduler(bool enabled) {
		lock(Gate) {
			var options=OptionsView() as Options ?? throw new InvalidOperationException("缺少配置文件");
			SaveOptions(options with {Scheduler=enabled});
		}
	}

	internal object Overview() {
		lock(Gate) return new { accounts=Accounts().ToDictionary(p=>p.Key,p=>p.Value.Level), qq=Accounts().ToDictionary(p=>p.Key,p=>p.Value.Qq?.ToString()),groups=Accounts().ToDictionary(p=>p.Key,p=>p.Value.Group?.ToString()), options=OptionsView() };
	}

	internal sealed record Options(bool Qq,bool Scheduler,bool Initiative,bool ChatFlow,bool QqMedia,bool Web,bool Documents,bool Python,int StartHour,int EndHour,int WebPort);

	// 仅公开可调整的开关，程序路径、令牌和启动参数不进入网页。
	internal object? OptionsView() {
		if(settingsFile==null)return null;
		lock(Gate) {
			var cfg=JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsFile))!;
			var p=cfg.Plugins;
			return new Options(p.Qq,p.Scheduler,p.Initiative,p.ChatFlow,p.QqMedia,p.Web,p.Documents,p.Python,p.StartHour,p.EndHour,cfg.WebPort);
		}
	}
	// 启动参数表单不覆盖另一个管理员刚切换的在线提醒状态。
	internal void SaveStartupOptions(Options options) {
		lock(Gate) SaveOptions(options with {Scheduler=SchedulerEnabled});
	}
	internal void SaveOptions(Options o) {
		if(settingsFile==null || o.WebPort is <1 or >65535 || o.StartHour<0 || o.EndHour>24 || o.StartHour>=o.EndHour) throw new ArgumentException("端口或活动时段无效");
		lock(Gate) {
			var doc=JsonNode.Parse(File.ReadAllText(settingsFile))!.AsObject();
			var p=doc["Plugins"]?.Deserialize<PluginSettings>()??new();
			if((o.Documents||o.Python) && string.IsNullOrWhiteSpace(p.Interpreter)) throw new ArgumentException("请先配置解释器路径");
			doc["Plugins"]=JsonSerializer.SerializeToNode(p with {Qq=o.Qq,Scheduler=o.Scheduler,Initiative=o.Initiative,ChatFlow=o.ChatFlow,QqMedia=o.QqMedia,Web=o.Web,Documents=o.Documents,Python=o.Python,StartHour=o.StartHour,EndHour=o.EndHour});
			doc["WebPort"]=o.WebPort; SaveSettings(doc);
			schedulerEnabled=o.Scheduler;
		}
	}
	private void SaveSettings(JsonObject doc) =>
		WriteJsonAtomically(settingsFile!, doc.ToJsonString(new JsonSerializerOptions { WriteIndented=true }));

	// 在调用方持锁期间完成写入和替换，保证读者只会看到完整的 JSON 文件。
	private static void WriteJsonAtomically(string path,string json) {
		var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
		try {
			File.WriteAllText(temp,json);
			File.Move(temp,path,true);
		} finally { File.Delete(temp); }
	}

	// 管理员从账号侧绑定或解除 QQ，保留密码和权限。
	internal void SetQq(string name,string? id,bool group=false) {
		long? number=null;
		if(!string.IsNullOrEmpty(id)) {
			if(!long.TryParse(id,System.Globalization.NumberStyles.None,null,out var parsed) || parsed<=0 || parsed.ToString()!=id)
				throw new ArgumentException("QQ 号无效");
			number=parsed;
		}
		lock(Gate) {
			var accounts=Accounts();
			if(string.IsNullOrEmpty(name) || !accounts.TryGetValue(name,out var account)) throw new ArgumentException("请选择已有账号");
			if(number.HasValue && accounts.Any(p=>p.Key!=name && (group?p.Value.Group:p.Value.Qq)==number)) throw new ArgumentException("该 QQ 已绑定其他账号");
			accounts[name]=group?account with {Group=number}:account with {Qq=number};
			WriteJsonAtomically(AccountsFile,JsonSerializer.Serialize(accounts));
		}
	}
}
