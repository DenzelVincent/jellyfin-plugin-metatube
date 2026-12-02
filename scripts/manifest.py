#!/usr/bin/env python3
import copy
import hashlib
import json
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from urllib.error import URLError
from urllib.request import Request, urlopen

# Actions 会注入 GITHUB_REPOSITORY；本地默认值指向本分支，方便手动生成 manifest。
REPOSITORY = os.environ.get('GITHUB_REPOSITORY',
                            'DenzelVincent/jellyfin-plugin-metatube')

DIST_BRANCH = 'dist'

SOURCE_URL = ('https://github.com/{repository}/releases/download/'
              'v{version}/Jellyfin.MetaTube@v{version}.zip')
IMAGE_URL = ('https://raw.githubusercontent.com/{repository}/'
             'main/Jellyfin.Plugin.MetaTube/thumb.png')
RELEASES_API = ('https://api.github.com/repos/{repository}/releases?per_page=100')

BASE_VERSION_RE = re.compile(r'\d+(?:\.\d+)*')

# 首次发布时 dist 分支尚不存在，用它兜底；guid 必须与 Plugin.Id 一致。
SKELETON = [{
    'guid': '01cc53ec-c415-4108-bbd4-a684a9801a32',
    'name': 'MetaTube',
    'description': 'MetaTube 元数据插件（个人分支）：按演员自动创建合集、'
                   '多引擎翻译、演员名优选。',
    'overview': 'Jellyfin/Emby 元数据插件，依赖 MetaTube Server 提供数据。',
    'owner': 'DenzelVincent',
    'category': 'Metadata',
    'imageUrl': '',
    'versions': []
}]


def md5sum(filename: str) -> str:
    with open(filename, 'rb') as f:
        return hashlib.md5(f.read()).hexdigest()


def md5sum_url(url: str) -> str:
    digest = hashlib.md5()
    with urlopen(url, timeout=60) as response:
        for chunk in iter(lambda: response.read(1 << 16), b''):
            digest.update(chunk)
    return digest.hexdigest()


def get_jellyfin_version(csproj: str) -> str:
    tree = ET.parse(csproj)
    root = tree.getroot()

    for pkg in root.iter("PackageReference"):
        if pkg.attrib.get("Include") in ("Jellyfin.Controller", "Jellyfin.Model"):
            if m := BASE_VERSION_RE.match(pkg.attrib.get("Version", "")):
                return m.group()

    raise Exception("Jellyfin version not found")


def generate(filename, version, csproj) -> dict:
    return {
        'checksum': md5sum(filename),
        'changelog': '由 Actions 自动发布',
        'targetAbi': f'{get_jellyfin_version(csproj)}.0',
        'sourceUrl': SOURCE_URL.format(repository=REPOSITORY, version=version),
        'timestamp': datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'),
        'version': version
    }


def get_releases() -> list:
    """列出本仓库里带 Jellyfin 插件 zip 的 release。"""
    request = Request(RELEASES_API.format(repository=REPOSITORY),
                      headers={'Accept': 'application/vnd.github+json'})
    token = os.environ.get('GITHUB_TOKEN')
    if token:
        request.add_header('Authorization', f'Bearer {token}')

    with urlopen(request, timeout=30) as response:
        releases = json.load(response)

    result = []
    for release in releases:
        if release.get('draft') or not release.get('tag_name'):
            continue
        version = release['tag_name'].removeprefix('v')
        assets = {a['name']: a.get('browser_download_url')
                  for a in release.get('assets', [])}
        if not assets.get(f'Jellyfin.MetaTube@v{version}.zip'):
            continue
        result.append({
            'version': version,
            'asset': assets[f'Jellyfin.MetaTube@v{version}.zip'],
            'timestamp': release.get('published_at') or
                         datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'),
        })
    return result


def load_manifest() -> tuple[list, bool]:
    """读取 dist 分支的 manifest，返回 (manifest, 是否用了兜底骨架)。

    直接用 git 读分支而不是 raw.githubusercontent.com：后者有 CDN 缓存，
    可能返回旧 manifest 而静默丢版本。dist 不存在（首次发布）时用骨架。
    """
    try:
        subprocess.run(['git', 'fetch', '--quiet', 'origin',
                        f'refs/heads/{DIST_BRANCH}'], check=True)
        content = subprocess.run(['git', 'show', 'FETCH_HEAD:manifest.json'],
                                 check=True, capture_output=True, text=True).stdout
        return json.loads(content), False
    except (subprocess.CalledProcessError, OSError, ValueError) as e:
        print(f'warning: 读取已发布 manifest 失败，改用兜底骨架: {e}',
              file=sys.stderr)
        return copy.deepcopy(SKELETON), True


def main() -> None:
    filename = sys.argv[1]
    version = filename.split('@', maxsplit=1)[1] \
        .removeprefix('v') \
        .removesuffix('.zip')

    csproj = os.path.join(os.path.dirname(__file__),
                          "../Jellyfin.Plugin.MetaTube/Jellyfin.Plugin.MetaTube.csproj")

    manifest, used_skeleton = load_manifest()

    plugin = manifest[0]
    plugin['imageUrl'] = IMAGE_URL.format(repository=REPOSITORY)
    existing = {entry['version']: entry for entry in plugin['versions']}

    try:
        releases = get_releases()
    except (URLError, OSError, ValueError) as e:
        # 骨架读不到、release 列表也拿不到时，写出的 manifest 只剩本次构建，
        # 强推 dist 后会抹光历史版本；宁可让这次发布失败。
        if used_skeleton:
            print(f'error: 没有历史 manifest 且无法列出 release，'
                  f'继续发布会丢失全部历史版本: {e}', file=sys.stderr)
            sys.exit(1)
        print(f'warning: 无法列出 release，保留已有条目: {e}', file=sys.stderr)
        versions = [entry for entry in plugin['versions']
                    if entry['version'] != version]
        for entry in versions:
            entry['sourceUrl'] = SOURCE_URL.format(repository=REPOSITORY,
                                                   version=entry['version'])
    else:
        versions = []
        for release in releases:
            if release['version'] == version:
                continue  # 本次构建稍后补在最前面
            entry = existing.get(release['version'])
            if entry is None:
                # 旧 manifest 漏掉的版本按 release 资产补齐，保住完整历史。
                entry = {
                    'checksum': md5sum_url(release['asset']),
                    'changelog': '由 Actions 自动发布',
                    'targetAbi': f'{get_jellyfin_version(csproj)}.0',
                    'timestamp': release['timestamp'],
                    'version': release['version'],
                }
            entry['sourceUrl'] = SOURCE_URL.format(repository=REPOSITORY,
                                                   version=release['version'])
            versions.append(entry)

    plugin['versions'] = [generate(filename, version, csproj)] + versions

    with open('manifest.json', 'w') as f:
        json.dump(manifest, f, indent=2)


if __name__ == '__main__':
    main()