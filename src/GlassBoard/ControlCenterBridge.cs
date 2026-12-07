using System;
using System.Runtime.Serialization;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace GlassBoard;

// 控制中心 WinRT 进程内直调：WiFi/蓝牙无线电开关、已配对蓝牙列表、取消配对。
// 原实现常驻一个 powershell.exe 子进程执行内置 ControlCenter.ps1，走 stdin/stdout 的
// JSON 行协议；现改为进程内直调 Windows.Devices.*，运行时不产生任何 powershell.exe
// 子进程，行为与旧脚本逐项对齐（absent 语义、错误文案、列表行格式完全一致）。
//
// 线程模型：调用方（ControlCenterWindow.cs / IslandWindow.cs）全部在 Task.Run 后台线程
// 调这四个同步方法，方法内用 AsTask().GetAwaiter().GetResult() 同步等待（AsTask 扩展
// 来自 System.Runtime.WindowsRuntime，写法与 NotificationCenter.cs 一致）。Radio /
// BluetoothDevice / DeviceInformation 的 WinRT 元数据声明为 Both 线程模型，线程池
// MTA 直调可用（与 UserNotificationListener 那种线程仿射对象不同，无需 STA 包装）；
// 若个别环境实测抛 COM 线程模型异常，再仿 NotificationCenter.OnSta
// （NotificationCenter.cs:106 附近）加 STA 辅助执行。
[DataContract]
public sealed class CcReply
{
	[DataMember]
	public bool Ok;

	[DataMember]
	public string Error = "";

	[DataMember]
	public string Value = "";
}

public sealed class ControlCenterBridge : IDisposable
{
	private readonly object gate = new object();

	private bool stopped;

	public void Dispose()
	{
		stopped = true;
	}

	// 每次调用现取列表（比旧脚本启动时缓存一次更准）；任何异常按 absent 语义吞掉，
	// 与脚本 Get-Radio 的 try/catch 返回 null 一致。
	private static Radio FindRadioSafe(RadioKind kind)
	{
		try
		{
			var radios = Radio.GetRadiosAsync().AsTask().GetAwaiter().GetResult();
			if (radios == null)
			{
				return null;
			}
			foreach (Radio r in radios)
			{
				if (r != null && r.Kind == kind)
				{
					return r;
				}
			}
		}
		catch
		{
		}
		return null;
	}

	private static string RadioStateText(Radio r)
	{
		if (r == null)
		{
			return "absent";
		}
		return r.State == RadioState.On ? "on" : "off";
	}

	// 无线状态：Value = "wifi:on|bt:off"（absent 表示系统无该设备，不报错）
	public CcReply State()
	{
		lock (gate)
		{
			if (stopped)
			{
				return new CcReply
				{
					Error = "桥接已关闭"
				};
			}
			try
			{
				return new CcReply
				{
					Ok = true,
					Value = "wifi:" + RadioStateText(FindRadioSafe(RadioKind.WiFi)) + "|bt:" + RadioStateText(FindRadioSafe(RadioKind.Bluetooth))
				};
			}
			catch (Exception ex)
			{
				return new CcReply
				{
					Error = ex.Message
				};
			}
		}
	}

	public CcReply SetRadio(string kind, bool on)
	{
		lock (gate)
		{
			if (stopped)
			{
				return new CcReply
				{
					Error = "桥接已关闭"
				};
			}
			try
			{
				RadioKind target;
				if (kind == "wifi")
				{
					target = RadioKind.WiFi;
				}
				else if (kind == "bt")
				{
					target = RadioKind.Bluetooth;
				}
				else
				{
					return new CcReply
					{
						Error = "无线电设备不存在或不受支持"
					};
				}
				Radio radio = FindRadioSafe(target);
				if (radio == null)
				{
					return new CcReply
					{
						Error = "无线电设备不存在或不受支持"
					};
				}
				RadioAccessStatus status = radio.SetStateAsync(on ? RadioState.On : RadioState.Off).AsTask().GetAwaiter().GetResult();
				if (status != RadioAccessStatus.Allowed)
				{
					return new CcReply
					{
						Error = "系统拒绝更改无线电状态（" + status + "）"
					};
				}
				return new CcReply
				{
					Ok = true
				};
			}
			catch (Exception ex)
			{
				return new CcReply
				{
					Error = ex.Message
				};
			}
		}
	}

	// Value = 每行 "设备Id\t名称\t是否已连接"，多行以 \n 连接
	public CcReply BluetoothDevices()
	{
		lock (gate)
		{
			if (stopped)
			{
				return new CcReply
				{
					Error = "桥接已关闭"
				};
			}
			try
			{
				string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
				DeviceInformationCollection devices = DeviceInformation.FindAllAsync(selector).AsTask().GetAwaiter().GetResult();
				StringBuilder sb = new StringBuilder();
				foreach (DeviceInformation d in devices)
				{
					bool connected = false;
					try
					{
						BluetoothDevice bd = BluetoothDevice.FromIdAsync(d.Id).AsTask().GetAwaiter().GetResult();
						if (bd != null)
						{
							connected = bd.ConnectionStatus == BluetoothConnectionStatus.Connected;
						}
					}
					catch
					{
						// 单台读取失败跳过，不影响整表（与原脚本一致）
					}
					string name = d.Name;
					if (string.IsNullOrWhiteSpace(name))
					{
						name = "(未命名设备)";
					}
					if (sb.Length > 0)
					{
						sb.Append('\n');
					}
					sb.Append(d.Id).Append('\t').Append(name.Replace("\t", " ")).Append('\t').Append(connected);
				}
				return new CcReply
				{
					Ok = true,
					Value = sb.ToString()
				};
			}
			catch (Exception ex)
			{
				return new CcReply
				{
					Error = ex.Message
				};
			}
		}
	}

	public CcReply Unpair(string deviceId)
	{
		lock (gate)
		{
			if (stopped)
			{
				return new CcReply
				{
					Error = "桥接已关闭"
				};
			}
			try
			{
				BluetoothDevice bd = BluetoothDevice.FromIdAsync(deviceId).AsTask().GetAwaiter().GetResult();
				if (bd == null)
				{
					return new CcReply
					{
						Error = "设备不存在"
					};
				}
				// 取消配对走正式 API：设备信息的 Pairing 句柄（契约包内置），
				// 不照搬旧脚本对 BluetoothDevice 直接调 UnpairAsync 的动态巧合写法。
				DeviceUnpairingResult result = bd.DeviceInformation.Pairing.UnpairAsync().AsTask().GetAwaiter().GetResult();
				if (result.Status != DeviceUnpairingResultStatus.Unpaired)
				{
					return new CcReply
					{
						Error = "系统未能取消配对（" + result.Status + "）"
					};
				}
				return new CcReply
				{
					Ok = true
				};
			}
			catch (Exception ex)
			{
				return new CcReply
				{
					Error = ex.Message
				};
			}
		}
	}
}
