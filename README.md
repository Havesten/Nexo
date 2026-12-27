<div align="center">
  <img src="Nexo.Desktop/Assets/nexo-icon.png" width="88" alt="Nexo">
  <h1>Nexo</h1>
  <p>面向 Windows 的 Minecraft Java 版启动器</p>
  <p>
    <a href="https://github.com/Havesten/Nexo/archive/refs/heads/main.zip">下载源码</a> ·
    <a href="https://github.com/Havesten/Nexo/issues">问题反馈</a> ·
    <a href="LICENSE">许可证</a>
  </p>
</div>

Nexo Open 是 Nexo 的开源版。它将游戏安装、启动和内容管理整合在同一个界面中。

- 安装 Minecraft、主流模组加载器与整合包，分别管理各版本的游戏目录。
- 浏览 Modrinth 和 CurseForge 资源，管理模组依赖、存档、资源包、光影与截图。
- 支持微软账号登录、旧游戏目录迁移和可自定义的启动首页。

## 构建

在 Windows 上安装 .NET 10 SDK，然后运行以下命令。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-open.ps1 -Runtime win-x64
```

生成的 `artifact/nexo-open-win-x64/Nexo.exe` 需要 .NET 10 Windows 桌面运行时。微软登录需通过 `NEXO_MS_CLIENT_ID` 配置自己的、已获 Minecraft 服务访问权限的 OAuth 公共客户端 ID。

## 许可与致谢

依据 [Apache License 2.0 及附加条款](LICENSE) 分发。**分发 Nexo 或其衍生版本时，不得移除该程序所显示的 Nexo 版权声明。**

感谢 PCL Community 和各开源组件的贡献。[来源说明](NOTICE) · [第三方声明](THIRD-PARTY-NOTICES.md)
