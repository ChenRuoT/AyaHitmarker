# 致谢与资源说明

AyaHitmarker 是 [ChenRuoT/SimpleHitMarker](https://github.com/ChenRuoT/SimpleHitMarker) 的 IL2CPP 后继项目。
旧项目的 MIT 版权声明保留于 LICENSE.txt。

沿用旧项目致谢：感谢 [kmyuhkyuk](https://github.com/kmyuhkyuk)、
[Amands2Mello](https://github.com/Amands2Mello)、[qianyelinghua](https://github.com/qianyelinghua)
的 EFT 模组带来的启发。视觉设计参考 Battlefield 6 的命中与击杀反馈。
感谢 SPT / SPTushonka、BepInEx、Il2CppInterop 和 TextMeshPro 的开发者。

## 随包资源

ReleaseAssets/Icons 的三张基础图标、16 张军衔图标及 ReleaseAssets/Sounds 的四段音效
沿用旧项目 Public_Release 发布包（SimpleHitMarker.v1.0.3.7z），按新插件目录重新归类。
程序化命中标记、骷髅与徽记由本项目运行时生成。

## libsndfile（Native/libsndfile_x64.dll）

从 1.3.5.1 兼容性修复开始，OGG / MP3 / FLAC / WAV 由随包发布的
[libsndfile](https://libsndfile.github.io/libsndfile/) 1.2.2 解码（Windows x64 动态库，
未修改上游源码）。libsndfile 采用 **GNU LGPL 2.1**，完整许可文本见
`Native/libsndfile-COPYING.txt`；上游源码可从 <https://github.com/libsndfile/libsndfile>
获取。该 DLL 与插件主程序动态链接，替换/重新链接方式见 LGPL 2.1 §6。
WAV 另有本项目自带的纯 C# 解码器作为回退，不依赖该 DLL。

第三方游戏名称、标识与相关素材的权利属于各自权利人；本项目与相关游戏厂商无隶属关系。
MIT 许可适用于项目代码；此说明不授予第三方素材的额外权利。

构建依赖（游戏 interop、Unity、BepInEx）不包含在玩家安装包内。
