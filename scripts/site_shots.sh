#!/bin/bash
# 重新生成官网截图：用演示数据（虚构的用户名 / 路径 / 主机名）渲染中英文两套，缩到 1280 宽放进 site/assets/shots/。
set -euo pipefail
cd "$(dirname "$0")/.."
swift build 2>&1 | grep -v PlatformPath | tail -1
TMP=$(mktemp -d)
SHOTS="expanded collapsed toast toast-failed detail-nep detail-vasp detail-neb detail-confirm partitions history settings-rules settings-rule-editor expanded-idle costs jobs-starred jobs-history settings-push agents agents-sessions agents-perf desktop-pet-panel"
for l in zh en; do
  .build/debug/ServerIsland --render-preview "$TMP/$l" "$l" > /dev/null
  mkdir -p "site/assets/shots/$l"
  for f in $SHOTS; do
    # macOS 26 下 NSWindow.cacheDisplay 捕获 SwiftUI 设置页可能出空白图：若颜色数 <= 16 且目标已存在则保留原图
    if [[ "$f" == settings-* ]] && [ -f "site/assets/shots/$l/$f.png" ] && python3 -c "from PIL import Image; im=Image.open('$TMP/$l/$f.png').convert('RGB'); c=im.getcolors(maxcolors=32); exit(0 if (c is not None and len(c)<=16) else 1)"; then
      echo "⚠ 跳过空白设置截图：$l/$f.png（保留现有文件）"
      continue
    fi
    sips -Z 1280 "$TMP/$l/$f.png" --out "site/assets/shots/$l/$f.png" > /dev/null
  done
done
rm -rf "$TMP"
echo "✓ site/assets/shots 已更新"
