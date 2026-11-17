# FishAgent 的 QQ 接口与会话

入口是 NapCat 登录的专用号。私聊、临时私聊、群聊、通知和请求携带原始 OneBot 结构进入宿主。发件事件只记入流水，避免自我唤醒循环。聊天身份包含来源、发送人和私聊或群地址。切换对象时载入该会话近期六条以内的交互，最多约 8 KB，原生 DSH 会话按稳定编号恢复。日限额继续使用现有设置。按用户明确的遗忘请求刷新上下文时，也会清理用于连续交流的短期材料。

Fish 可通过 qq_help 发现本版本的 183 个账号业务动作，传精确名称查看参数。qq_call 执行并返回实际回执；长结果通过 qq_result 继续分页。常用动作包括 get_recent_contact、get_friend_list、get_group_list、get_msg、get_friend_msg_history、get_group_msg_history、send_private_msg、send_group_msg、delete_msg、set_friend_add_request 和 set_group_add_request。目标 user_id 或 group_id 由 Fish 选择；群管理权限取决于专用号在该群的角色。可操作范围以 NapCat 提供的能力和 QQ 服务端实际受理结果为准。账号凭据、底层网络数据包和 NapCat 维护操作不作为聊天工具提供。

qq_event 可按完整会话地址和事件 ID 查回本宿主收到的原始资料。图片沿用实际缓存传图；qq_save_file 可按 file_id 获取附件，保存到领地中 Fish 自选的路径。媒体和网页是否成功读取，以实际结果为准。qq_wake 创建时传 at 和 topic，id 可省略或使用任务名、旧 UUID。at 可用带时区的 ISO 时间、北京时间 yyyy-MM-dd HH:mm[:ss] 或 10m 等相对时间，宿主在运行期间到时唤醒 Fish。修改或取消沿用相同 ID，控制记录在 runtime/wakeups。没有输入也没有到期事项时不会空转调用模型。接入新联系人意味着其新消息也可能交给已选的模型服务。

网页使用 DSH 原生服务。web_fetch 读取网页；web_search 的可见性还取决于当前模型路由及搜索服务。PowerShell 使用 DSH 的 Windows workspace-write 执行器，领地作为写权限根。该机制约束典型文件写入并使用会话临时目录；网络访问、读取及外部在线服务不受同样的文件边界约束。DSH 如果申请一次性提升，主号私聊会收到操作详情和随机票据，仅主号私聊的单次允许或拒绝有效。

额外 MCP 可由 fish.local.json 的 McpServers 配置注册，例如每项含 Name、Command（已安装程序的绝对路径）、Args。编译好的可信 .NET 扩展可通过 ComponentAssemblies 加载，每个公开 IFishComponent 实现的 Register 方法注册输入、输出、工具服务及自己的后台工作。修改组件配置后重启宿主。组件本身以宿主权限运行，应按实际授予该组件的信任管理。

本次从零开始仅清理这台电脑上已识别的 FishAgent 生产上下文、原生会话及其投影、QQ 处理流水、迁入摘要、长期记忆和人格。QQ 服务端和客户端聊天记录、共享 DSH 附件、旧桥卸载备份与 Fish 的作品各有独立生命周期。启动时不会自动灌入旧摘要。Fish 仍可通过 QQ 接口按需查看真实账号历史。新人格可通过主号发送 /人格初始化 加初稿；新记忆由 Fish 明确调用工具形成。
