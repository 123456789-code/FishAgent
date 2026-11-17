using System.Diagnostics;
using System.Text.Json;
using FishAgent;

namespace FishDesktop;

// Windows 桌面入口；宿主仍可在服务器上独立运行。
internal static class Program {
	[STAThread]
	private static void Main(string[] args) {
		ApplicationConfiguration.Initialize();
		try {
			var file=args.Length==1?Path.GetFullPath(args[0]):FindSettings();
			var settings=JsonSerializer.Deserialize<Settings>(File.ReadAllText(file))!;
			var state=Path.GetFullPath(settings.StateDirectory,Path.GetDirectoryName(file)!);
			using var mutex=new Mutex(true,LocalChat.PipeFor(state)+"-tray",out var first);
			if(!first) {MessageBox.Show("托盘入口已运行。");return;}
			if(Directory.Exists(state) && LocalChat.HostHasLease(state)) {MessageBox.Show("已有宿主占用状态目录。请先完整退出旧宿主，再启动此版本。");return;}
			Directory.CreateDirectory(state);
			var access=new AccessControl(state,file);
			if(!access.HasRoot && !SetupRoot(access)) return;
			using var tray=new TrayHost(file,state);
			Application.Run(tray);
		} catch(Exception e) { MessageBox.Show(e.Message,"FishAgent 启动失败"); }
	}

	private static string FindSettings() {
		for(var dir=new DirectoryInfo(AppContext.BaseDirectory);dir!=null;dir=dir.Parent) {
			var file=Path.Combine(dir.FullName,"fish.local.json");
			if(File.Exists(file)) return file;
		}
		throw new FileNotFoundException("请将 fish.local.json 放在程序目录，或传入配置文件路径。");
	}

	// 仅首次启动时由本机用户建立独立的 root 凭据。
	private static bool SetupRoot(AccessControl access) {
		using var form=new Form {Text="初始化 WebUI root 账号",ClientSize=new Size(370,145),StartPosition=FormStartPosition.CenterScreen};
		var label=new Label {Text="设置 root 密码（至少 10 个字符）",Left=20,Top=18,AutoSize=true};
		var password=new TextBox {UseSystemPasswordChar=true,Left=20,Top=50,Width=325,MaxLength=256};
		var submit=new Button {Text="保存并启动",Left=230,Top=90,Width=115};
		bool saving=false;
		form.FormClosing+=(_,e)=>{if(saving)e.Cancel=true;};
		submit.Click+=async (_,_)=>{
			if(saving)return;
			var secret=password.Text;
			saving=true;
			password.Enabled=submit.Enabled=false;
			submit.Text="正在保存…";
			try {
				await Task.Run(()=>access.SetAccount("root",secret,0,true));
			} catch(Exception e) {
				MessageBox.Show(form,e.Message,"保存 root 账号失败");
				return;
			} finally {
				saving=false;
				password.Enabled=submit.Enabled=true;
				submit.Text="保存并启动";
			}
			form.DialogResult=DialogResult.OK;
		};
		form.Controls.AddRange([label,password,submit]);form.AcceptButton=submit;
		return form.ShowDialog()==DialogResult.OK;
	}
}

// 管理托盘所属的宿主和应急聊天窗口，退出时等待宿主释放会话。
internal sealed class TrayHost : ApplicationContext {
	private readonly NotifyIcon Icon;
	private readonly string FileName, State;
	
	private Process Host;
	private readonly List<Process> Consoles=[];
	private readonly System.Windows.Forms.Timer Watch=new(){Interval=700};
	private bool Closing;
	internal TrayHost(string file,string state) {
		FileName=file;State=state;
		Host=StartHost();
		var menu=new ContextMenuStrip();
		menu.Items.Add("打开 WebUI",null,(_,_)=>OpenWeb());
		menu.Items.Add("打开应急对话控制台",null,(_,_)=>Consoles.Add(Start("local-chat",false)));
		menu.Items.Add("完整退出",null,async (_,_)=>await ShutdownAsync());
		Icon=new NotifyIcon {Text="FishAgent · 御坂澪",Icon=SystemIcons.Application,ContextMenuStrip=menu,Visible=true};
		Icon.DoubleClick+=(_,_)=>OpenWeb();
		Watch.Tick+=(_,_)=>{
			if(Closing || !Host.HasExited) return;
			if(Host.ExitCode==75) {Host.Dispose();Host=StartHost();return;}
			Watch.Stop();
			MessageBox.Show($"宿主已退出，退出码 {Host.ExitCode}。详情见 {Path.Combine(State,"tray-host.log")}。","FishAgent");
			ExitThread();
		};
		Watch.Start();
	}
	private async void OpenWeb() {
		try {await WebChat.OpenAsync(State);}
		catch(Exception e){MessageBox.Show("WebUI 尚未就绪："+e.Message);}
	}
	private Process Start(string role,bool hidden) {
		var info=new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"FishAgent.exe")){UseShellExecute=false,CreateNoWindow=hidden,
			RedirectStandardOutput=hidden,RedirectStandardError=hidden};
		info.ArgumentList.Add(role);info.ArgumentList.Add(FileName);info.Environment["FISH_TRAY_HOST"]="1";
		return Process.Start(info)??throw new IOException("无法启动 FishAgent");
	}
	private Process StartHost() {
		var child=Start("run",true);
		var gate=new object();
		DataReceivedEventHandler log=(_,e)=>{if(e.Data!=null) lock(gate) {try{File.AppendAllText(Path.Combine(State,"tray-host.log"),$"{DateTimeOffset.Now:O} {e.Data}{Environment.NewLine}");}catch(IOException){}}};
		child.OutputDataReceived+=log;child.ErrorDataReceived+=log;child.BeginOutputReadLine();child.BeginErrorReadLine();
		return child;
	}
	private async Task ShutdownAsync() {
		if(Closing)return;Closing=true;Watch.Stop();
		while(!Host.HasExited) {
			if(!Host.HasExited && LocalChat.HostHasLease(State)) {
				try {File.WriteAllText(Path.Combine(State,"stop.request"),"stop");}
				catch(IOException) when(Host.HasExited) {}
			}
			await Task.Delay(300);
		}
		ExitThread();
	}
	protected override void Dispose(bool disposing) {
		if(disposing) {
			foreach(var process in Consoles){if(!process.HasExited)process.Kill();process.Dispose();}
			Watch.Dispose();Icon.Visible=false;Icon.ContextMenuStrip?.Dispose();Icon.Dispose();Host.Dispose();
		}
		base.Dispose(disposing);
	}
}
