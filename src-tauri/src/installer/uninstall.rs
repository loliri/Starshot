use anyhow::Context;
use std::{
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
};
use tokio::io::{AsyncReadExt, AsyncSeekExt, AsyncWriteExt};
use windows::Win32::System::Threading::CREATE_NO_WINDOW;

use crate::utils::error::{return_ta_result, TAResult};

lazy_static::lazy_static!(
    pub static ref DELETE_SELF_ON_EXIT_PATH: std::sync::RwLock<Option<String>> = std::sync::RwLock::new(None);
);

pub fn run_clear_empty_dirs(path: &Path) -> Result<(), std::io::Error> {
    let entries = std::fs::read_dir(path)?;
    for entry in entries {
        let entry = entry?;
        let path = entry.path();
        if path.is_dir() {
            run_clear_empty_dirs(&path)?;
            let entries = std::fs::read_dir(&path)?;
            if entries.count() == 0 {
                std::fs::remove_dir(&path)?;
            }
        }
    }
    Ok(())
}

pub fn delete_dir_if_empty(path: &Path) -> Result<(), std::io::Error> {
    let entries = std::fs::read_dir(path)?;
    if entries.count() == 0 {
        std::fs::remove_dir(path)?;
    }
    Ok(())
}

pub async fn rm_list(key: Vec<PathBuf>) -> Vec<String> {
    let mut set = tokio::task::JoinSet::new();
    for path in key {
        set.spawn(tokio::task::spawn_blocking(move || {
            let path = Path::new(&path);
            if path.exists() {
                let res = std::fs::remove_file(path);
                if res.is_err() {
                    return Err(format!("Failed to remove file: {:?}", res.err()));
                }
            }
            Ok(())
        }));
    }
    let res = set.join_all().await;
    let errs: Vec<String> = res
        .into_iter()
        .filter_map(|r| r.err())
        .map(|e| e.to_string())
        .collect();
    errs
}

pub async fn clear_empty_dirs(key: String) -> anyhow::Result<()> {
    tokio::task::spawn_blocking(move || {
        let path = Path::new(&key);
        run_clear_empty_dirs(path)?;
        delete_dir_if_empty(path)?;
        Ok(())
    })
    .await
    .context("CLEAR_EMPTY_DIR_ERR")?
}

/// 卸载时要清理的应用注册表项，对应配置 `uninstallRegistry` 的每一项。
///
/// - 只给 `key`：删除 `hive\key` 整棵子树。
/// - 同时给 `value` 和 `target`：先读 `hive\key` 下 `value` 的字符串值 `v`，
///   删除 `hive\{target}`（`{}` 由 `v` 替换）整棵子树，再删除 `hive\key` 本身。
///   用于目标键名只能在卸载时从源键读出的情况：WinAppSDK 的通知注册会把 COM
///   激活器的 CLSID 写进 AUMID 键的 `CustomActivator` 值，键名每次注册都不同。
#[derive(serde::Deserialize, serde::Serialize, Clone, Debug)]
pub struct UninstallRegistryItem {
    /// "HKCU" 或 "HKLM"
    pub hive: String,
    /// 要删除的键，相对 hive
    pub key: String,
    /// 需要先从 `key` 读出的值名
    #[serde(default)]
    pub value: Option<String>,
    /// 读出的值填入 `{}` 后要删除的键，相对 hive
    #[serde(default)]
    pub target: Option<String>,
}

fn registry_hive(hive: &str) -> Option<(&'static str, &'static windows_registry::Key)> {
    match hive.trim().to_ascii_uppercase().as_str() {
        "HKCU" | "HKEY_CURRENT_USER" => Some(("HKCU", windows_registry::CURRENT_USER)),
        "HKLM" | "HKEY_LOCAL_MACHINE" => Some(("HKLM", windows_registry::LOCAL_MACHINE)),
        _ => None,
    }
}

/// 删除 `hive\key` 整棵子树。键不存在视为已清理，只有真删不掉才返回 Err。
fn remove_registry_tree(
    hive: &windows_registry::Key,
    hive_name: &str,
    key: &str,
) -> Result<(), String> {
    // remove_tree 对不存在的键也报错，先探测一次，把「本来就没有」和「删不掉」分开
    if hive.options().read().open(key).is_err() {
        return Ok(());
    }
    hive.remove_tree(key)
        .map_err(|e| format!("{hive_name}\\{key}: {e}"))
}

/// 卸载时清理应用注册的注册表项。单项失败只记日志，不阻断卸载。
pub fn cleanup_registry(items: &[UninstallRegistryItem]) {
    // 第一遍只处理「值引用」项：必须在源键被删之前把目标键名读出来，
    // 这样结果与配置里的书写顺序无关
    for item in items {
        let (Some(value), Some(target)) = (item.value.as_deref(), item.target.as_deref()) else {
            continue;
        };
        let Some((hive_name, hive)) = registry_hive(&item.hive) else {
            tracing::warn!("UNINSTALL_REG_ERR: unknown hive {}", item.hive);
            continue;
        };
        let read = hive
            .options()
            .read()
            .open(&item.key)
            .and_then(|key| key.get_string(value));
        let referenced = match read {
            Ok(v) if !v.trim().is_empty() => v.trim().to_string(),
            Ok(_) => {
                tracing::info!(
                    "UNINSTALL_REG_SKIP: {hive_name}\\{}\\{value} is empty",
                    item.key
                );
                continue;
            }
            Err(e) => {
                tracing::info!(
                    "UNINSTALL_REG_SKIP: {hive_name}\\{}\\{value} not found: {e}",
                    item.key
                );
                continue;
            }
        };
        let target_key = target.replace("{}", &referenced);
        match remove_registry_tree(&hive, hive_name, &target_key) {
            Ok(()) => tracing::info!("UNINSTALL_REG: removed {hive_name}\\{target_key}"),
            Err(e) => tracing::warn!("UNINSTALL_REG_ERR: {e}"),
        }
    }
    // 第二遍：删每一项自己的键
    for item in items {
        let Some((hive_name, hive)) = registry_hive(&item.hive) else {
            continue; // 第一遍已经警告过非法 hive
        };
        match remove_registry_tree(&hive, hive_name, &item.key) {
            Ok(()) => tracing::info!("UNINSTALL_REG: removed {hive_name}\\{}", item.key),
            Err(e) => tracing::warn!("UNINSTALL_REG_ERR: {e}"),
        }
    }
}

/// 值是不是 GUID 形态（`{46B744B4-...}` 或不带括号），用来确认读到的确实是 CLSID 再去删
fn is_guid_like(value: &str) -> bool {
    let inner = value.trim().trim_start_matches('{').trim_end_matches('}');
    inner.len() == 36 && inner.chars().all(|c| c.is_ascii_hexdigit() || c == '-')
}

/// 清理未打包 WinUI 应用的通知身份。应用调用 WinAppSDK 的 AppNotificationManager.Register()
/// 后，系统会在 HKCU 留下三样东西，应用退出时不会自己清：
/// - `Software\Classes\AppUserModelId\{AUMID}`：DisplayName / IconUri / CustomActivator
/// - `Software\Classes\CLSID\{CustomActivator}`：通知点击时拉起应用的 COM 激活器
///   （LocalServer32 指向应用 exe）
/// - IconUri 指向的通知小图标缓存
/// 按 kachina 的约定 AUMID = 主程序文件名（不含扩展名）。键不存在（应用没用通知）
/// 就什么也不做；单项失败只记日志，不阻断卸载。
pub fn cleanup_notification_identity(exe_name: &str) {
    let Some(aumid) = Path::new(exe_name).file_stem().and_then(|s| s.to_str()) else {
        return;
    };
    if aumid.is_empty() {
        return;
    }
    let aumid_key = format!("Software\\Classes\\AppUserModelId\\{aumid}");
    let Ok(key) = windows_registry::CURRENT_USER
        .options()
        .read()
        .open(&aumid_key)
    else {
        tracing::info!("UNINSTALL_AUMID_SKIP: HKCU\\{aumid_key} not found");
        return;
    };
    // 激活器 CLSID：只有读出来确实是 GUID 才删，防止值被改坏时误删别的键
    if let Ok(activator) = key.get_string("CustomActivator") {
        if is_guid_like(&activator) {
            let clsid_key = format!("Software\\Classes\\CLSID\\{}", activator.trim());
            if let Err(e) = remove_registry_tree(&windows_registry::CURRENT_USER, "HKCU", &clsid_key)
            {
                tracing::warn!("UNINSTALL_AUMID_ERR: {e}");
            } else {
                tracing::info!("UNINSTALL_AUMID: removed HKCU\\{clsid_key}");
            }
        }
    }
    // 图标缓存：路径以 IconUri 为准，不自己猜位置
    if let Ok(icon) = key.get_string("IconUri") {
        let icon = icon.trim();
        if !icon.is_empty() && Path::new(icon).is_file() {
            if let Err(e) = std::fs::remove_file(icon) {
                tracing::warn!("UNINSTALL_AUMID_ERR: remove {icon}: {e}");
            }
        }
    }
    drop(key);
    if let Err(e) = remove_registry_tree(&windows_registry::CURRENT_USER, "HKCU", &aumid_key) {
        tracing::warn!("UNINSTALL_AUMID_ERR: {e}");
    } else {
        tracing::info!("UNINSTALL_AUMID: removed HKCU\\{aumid_key}");
    }
}

/// 展开 `%VAR%` 形式的环境变量；未定义的变量和落单的 `%` 原样保留。
fn expand_env_vars(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let mut rest = input;
    while let Some(start) = rest.find('%') {
        out.push_str(&rest[..start]);
        let after = &rest[start + 1..];
        match after.find('%') {
            // end > 0：`%NAME%`，变量不存在时原样保留
            Some(end) if end > 0 => {
                match std::env::var(&after[..end]) {
                    Ok(v) => out.push_str(&v),
                    Err(_) => {
                        out.push('%');
                        out.push_str(&after[..=end]);
                    }
                }
                rest = &after[end + 1..];
            }
            // `%%` 或落单的 `%`：原样输出，跳出避免死循环
            _ => {
                out.push('%');
                rest = after;
                break;
            }
        }
    }
    out.push_str(rest);
    out
}

#[derive(serde::Deserialize, serde::Serialize, Clone, Debug)]
pub struct RunUninstallArgs {
    source: String,
    files: Vec<String>,
    user_data_path: Vec<String>,
    extra_uninstall_path: Vec<String>,
    reg_name: String,
    uninstall_name: String,
    #[serde(default)]
    registry: Option<Vec<UninstallRegistryItem>>,
    /// 主程序文件名（如 Starshot.exe），用于按 AUMID 约定定位通知身份
    #[serde(default)]
    exe_name: Option<String>,
}
pub async fn run_uninstall_with_args(args: RunUninstallArgs) -> TAResult<Vec<String>> {
    run_uninstall(
        args.source,
        args.files,
        args.user_data_path,
        args.extra_uninstall_path,
        args.reg_name,
        args.uninstall_name,
        args.registry,
        args.exe_name,
    )
    .await
}

#[tauri::command]
pub async fn run_uninstall(
    source: String,
    files: Vec<String>,
    user_data_path: Vec<String>,
    extra_uninstall_path: Vec<String>,
    reg_name: String,
    uninstall_name: String,
    registry: Option<Vec<UninstallRegistryItem>>,
    exe_name: Option<String>,
) -> TAResult<Vec<String>> {
    let exe_path = std::env::current_exe().context("GET_EXE_PATH_ERR")?;
    // check if exe_path is in source
    if DELETE_SELF_ON_EXIT_PATH.read().unwrap().is_none() && exe_path.starts_with(&source) {
        let tmp_dir = std::env::temp_dir();
        let mut tmp_uninstaller_path = tmp_dir.join(format!(
            "kachina.uninst.{}.exe",
            chrono::Utc::now().timestamp()
        ));
        // try to move current exe to tmp_uninstaller_path
        let res = tokio::fs::rename(&exe_path, &tmp_uninstaller_path).await;
        if res.is_err() {
            // move fail, maybe exe and tempdir is not in the same partition
            // try move to parent dir
            let source_parent = Path::new(&source).parent();
            if let Some(source_parent) = source_parent {
                tmp_uninstaller_path = source_parent.join(format!(
                    "kachina.uninst.{}.exe",
                    chrono::Utc::now().timestamp()
                ));
                tokio::fs::rename(&exe_path, &tmp_uninstaller_path)
                    .await
                    .context("SELF_UNINSTALL_ERR")?;
            } else {
                return return_ta_result(
                    "Insecure uninstall: installer is in root dir".to_string(),
                    "INSECURE_UNINSTALL_ERR",
                );
            }
        }
        // write delete_on_exit value
        DELETE_SELF_ON_EXIT_PATH
            .write()
            .unwrap()
            .replace(tmp_uninstaller_path.to_string_lossy().to_string());
    }

    let mut delete_list = files
        .iter()
        .map(|f| Path::new(source.as_str()).join(f))
        .filter(|f| f.exists() && *f != exe_path)
        .collect::<Vec<_>>();
    if !exe_path.starts_with(&source) {
        // external uninstaller
        delete_list.push(Path::new(source.as_str()).join(uninstall_name));
    }
    let res = rm_list(delete_list).await;

    // delete user data
    // merge user_data_path and extra_uninstall_path
    // 路径支持 %VAR% 环境变量（如 %LOCALAPPDATA%），配置里不必写死用户名
    let to_be_delete = [&user_data_path[..], &extra_uninstall_path[..]].concat();
    for pathstr in to_be_delete.iter() {
        let pathstr = expand_env_vars(pathstr);
        let path = Path::new(&pathstr);
        if path.exists() {
            // check if is file or dir
            if path.is_file() {
                tokio::fs::remove_file(path)
                    .await
                    .map_err(|e| {
                        anyhow::anyhow!("Failed to remove user data file {}: {:?}", pathstr, e)
                    })
                    .context("RM_USERDATA_ERR")?;
            } else {
                tokio::fs::remove_dir_all(path)
                    .await
                    .map_err(|e| {
                        anyhow::anyhow!("Failed to remove user data folder {}: {:?}", pathstr, e)
                    })
                    .context("RM_USERDATA_ERR")?;
            }
        }
    }

    // recursively delete empty folders
    clear_empty_dirs(source).await?;

    // delete registry - try both HKLM and HKCU since installation could have used either
    let reg_path = format!("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{reg_name}");
    let _ = windows_registry::LOCAL_MACHINE.remove_tree(&reg_path);
    let _ = windows_registry::CURRENT_USER.remove_tree(&reg_path);

    // 应用自己注册的项（通知身份、CLSID、设置等），由配置 uninstallRegistry 声明
    if let Some(items) = registry.as_deref() {
        cleanup_registry(items);
    }
    // 未打包 WinUI 应用的通知身份（WinAppSDK 写在 HKCU，应用退出不清）。
    // AUMID = 主程序文件名，不需要配置声明
    if let Some(exe_name) = exe_name.as_deref() {
        cleanup_notification_identity(exe_name);
    }
    // 应用自己的设置键 HKCU\Software\{regName}，与 Uninstall\{regName} 同一个名字
    if let Err(e) = remove_registry_tree(
        &windows_registry::CURRENT_USER,
        "HKCU",
        &format!("Software\\{reg_name}"),
    ) {
        tracing::warn!("UNINSTALL_REG_ERR: {e}");
    }

    Ok(res)
}

pub fn delete_self_on_exit() {
    let path = DELETE_SELF_ON_EXIT_PATH.read().unwrap();
    if path.is_none() {
        return;
    }
    let path = path.as_ref().unwrap();
    // run the cmd file with window hidden
    #[allow(clippy::zombie_processes)]
    let _ = std::process::Command::new("cmd")
        .arg("/C")
        .arg("ping")
        .arg("127.0.0.1")
        .arg("-n")
        .arg("2")
        .arg("&")
        .arg("del")
        .arg("/f")
        .arg("/q")
        .arg(path)
        .creation_flags(CREATE_NO_WINDOW.0)
        .spawn()
        .unwrap();
}

#[derive(serde::Deserialize, serde::Serialize, Clone, Debug)]
pub struct CreateUninstallerArgs {
    source: String,
    uninstaller_name: String,
    updater_name: String,
}
pub async fn create_uninstaller_with_args(args: CreateUninstallerArgs) -> TAResult<()> {
    create_uninstaller(args.source, args.uninstaller_name, args.updater_name).await
}

#[tauri::command]
pub async fn create_uninstaller(
    source: String,
    uninstaller_name: String,
    updater_name: String,
) -> TAResult<()> {
    let source = Path::new(&source);
    let uninstaller_path = source.join(uninstaller_name);
    let updater_path = source.join(updater_name);
    let current_exe_path = std::env::current_exe().context("GET_EXE_PATH_ERR")?;
    let updater_is_self = current_exe_path == updater_path;
    if !updater_is_self {
        // else, overwrite uninstaller and updater
        let mut self_configured_mmap = crate::local::get_base_with_config().await?;
        let output_file = tokio::fs::File::create(&uninstaller_path)
            .await
            .context("CREATE_UNINSTALLER_ERR")?;
        let mut output = tokio::io::BufWriter::new(output_file);
        tokio::io::copy(&mut self_configured_mmap, &mut output)
            .await
            .context("CREATE_UNINSTALLER_ERR")?;
        // flush
        output.flush().await.context("CREATE_UNINSTALLER_ERR")?;
        // drop
        drop(output);
        // open again with rw
        clear_index_mark(&uninstaller_path).await?;
        // find
        tokio::fs::copy(&uninstaller_path, &updater_path)
            .await
            .context("CREATE_UPDATER_ERR")?;
    } else {
        // try modify updater, if fail, silently ignore
        let _ = clear_index_mark(&updater_path).await;
    }
    Ok(())
}
pub async fn clear_index_mark(path: &PathBuf) -> anyhow::Result<()> {
    // open again with rw
    let mut output_file = tokio::fs::OpenOptions::new()
        .read(true)
        .write(true)
        .open(&path)
        .await
        .context("SELF_UPDATE_ERR")?;
    // read first 256 bytes to buffer
    let mut buffer = [0u8; 256];
    output_file
        .read_exact(&mut buffer)
        .await
        .context("SELF_UPDATE_ERR")?;

    // check ! and K
    let mark_pos = buffer.windows(2).position(|w| w == b"!K".as_ref());
    if let Some(mark_pos) = mark_pos {
        // check if equals !KachinaInstaller!
        let mark_str = "!KachinaInstaller!";
        let mark_real = String::from_utf8_lossy(&buffer[mark_pos..mark_pos + mark_str.len()]);
        if mark_real == mark_str {
            let index_start = mark_pos + mark_str.len();
            // PE header replaced with index. Remove it.
            // write 5*4 bytes of 0 after index_start
            output_file
                .seek(tokio::io::SeekFrom::Start(index_start as u64))
                .await
                .context("SELF_UPDATE_ERR")?;
            let zero = [0u8; 5 * 4];
            output_file
                .write_all(&zero)
                .await
                .context("SELF_UPDATE_ERR")?;
        }
    }
    // close file
    output_file.flush().await.context("SELF_UPDATE_ERR")?;
    output_file.sync_all().await.context("SELF_UPDATE_ERR")?;
    drop(output_file);
    Ok(())
}
