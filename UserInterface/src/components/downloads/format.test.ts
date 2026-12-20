// 下载页路径比较工具测试：completed 触发 scan-games 时不能因尾分隔符/斜杠方向/Windows 大小写误判目录。
import { describe, expect, it } from 'vitest'
import { isSameGameDirectory, normalizeGamePathForComparison } from './format'

describe('normalizeGamePathForComparison / isSameGameDirectory', () => {
  it('Windows 盘符路径统一斜杠、去尾分隔符并忽略大小写', () => {
    const canonical = normalizeGamePathForComparison('C:\\Games\\.minecraft')
    expect(canonical).toBe('c:/games/.minecraft')
    expect(normalizeGamePathForComparison('c:\\games\\.minecraft\\')).toBe(canonical)
    expect(normalizeGamePathForComparison('C:/Games/.minecraft///')).toBe(canonical)
    expect(normalizeGamePathForComparison('  C:\\Games\\..\\Games\\.minecraft\\  ')).toBe('c:/games/../games/.minecraft')
    expect(isSameGameDirectory('C:\\Games\\.minecraft\\', 'c:/games/.minecraft')).toBe(true)
    expect(isSameGameDirectory('C:/Games/.minecraft/', 'c:\\games\\.minecraft')).toBe(true)
  })

  it('UNC 路径同样忽略大小写并统一斜杠', () => {
    expect(isSameGameDirectory('\\\\Server\\Share\\Minecraft\\', '//server/share/minecraft')).toBe(true)
    expect(isSameGameDirectory('\\\\Server\\Share\\Minecraft', '//server/share/other')).toBe(false)
  })

  it('POSIX 路径保留大小写，仅处理尾部分隔符', () => {
    expect(isSameGameDirectory('/Users/Alice/.minecraft/', '/Users/Alice/.minecraft')).toBe(true)
    expect(isSameGameDirectory('/Users/Alice/.minecraft', '/users/alice/.minecraft')).toBe(false)
    expect(normalizeGamePathForComparison('/Users/Alice/.minecraft///')).toBe('/Users/Alice/.minecraft')
  })

  it('盘符根目录保留末尾斜杠；不同目录、空串与纯空白不视为相同', () => {
    expect(normalizeGamePathForComparison('C:\\')).toBe('c:/')
    expect(isSameGameDirectory('C:\\', 'c:/')).toBe(true)
    expect(isSameGameDirectory('C:\\Games\\.minecraft', 'D:\\Games\\.minecraft')).toBe(false)
    expect(isSameGameDirectory('', '')).toBe(false)
    expect(isSameGameDirectory('   ', '   ')).toBe(false)
    expect(isSameGameDirectory('C:\\Games\\.minecraft', '')).toBe(false)
  })
})
