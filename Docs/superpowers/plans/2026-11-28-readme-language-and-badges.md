# ReTran README Language and Badges Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Hiển thị đầy đủ English/Tiếng Việt căn trái và bốn badge CI passing/Release/License Apache 2.0/.NET 10 trên cả hai README.

**Architecture:** Sửa trực tiếp Markdown ở đầu/cuối hai file, giữ nguyên logo và nội dung còn lại. Validation assert trên HTML do GitHub Markdown renderer tạo ra, không cần test .NET.

**Tech Stack:** GitHub-flavored Markdown, Shields.io badge, GitHub CLI.

**Spec:** `Docs/superpowers/specs/2026-11-28-readme-language-and-badges-design.md`

## Global Constraints

- Chỉ đổi `README.md`, `README.vn.md` và tài liệu spec/plan của thay đổi.
- Hai ngôn ngữ đều hiển thị đầy đủ `English | Tiếng Việt`, căn trái, ngôn ngữ hiện tại in đậm, ngôn ngữ còn lại liên kết.
- Đủ bốn badge CI passing, Release, License Apache 2.0 và .NET 10, theo đúng thứ tự.
- Không sửa production code/test; không merge/push nếu chưa có chỉ đạo tiếp theo.

## Review Focus

- Sai link giữa hai README — validation Step 1/4.
- Thiếu một ngôn ngữ hoặc sai ngôn ngữ in đậm — validation Step 1/4.
- Badge thiếu, sai workflow/release/license URL hoặc sai .NET version — validation Step 1/4.
- Link đơn lẻ cuối file còn sót — validation Step 1/4.
- Layout HTML bị vỡ khi GitHub render — preview Step 4.

---

### Task 1: Cập nhật navigation và badge trên hai README

**Files:**
- Modify: `README.md`
- Modify: `README.vn.md`
- Modify: `Docs/superpowers/specs/2026-11-28-readme-language-and-badges-design.md`
- Modify: `Docs/superpowers/plans/2026-11-28-readme-language-and-badges.md`

**Interfaces:**
- Consumes: thiết kế đã duyệt trong spec.
- Produces: navigation hai ngôn ngữ căn trái và bốn badge ở giữa dưới title.

- [ ] **Step 1: Đồng bộ base và chạy validation RED**

Fetch `origin`, tạo branch `readme-language-badges` từ `origin/master` nếu chưa có. Tạo script PowerShell tạm ngoài repo: render cả hai README bằng `gh api markdown -f mode=gfm`, rồi assert trên HTML rằng navigation có đúng hai link/ngôn ngữ in đậm, bốn badge đúng URL và thứ tự, không có link ngôn ngữ đơn lẻ cuối trang.

Run script trước khi sửa. Expected: FAIL vì navigation hiện chỉ có một ngôn ngữ và chưa có bốn badge.

- [ ] **Step 2: Thay navigation đầu file**

`README.md` dùng đúng:
```html
<p><a href="README.md"><strong>English</strong></a> | <a href="README.vn.md">Tiếng Việt</a></p>
```

`README.vn.md` dùng đúng:
```html
<p><a href="README.md">English</a> | <a href="README.vn.md"><strong>Tiếng Việt</strong></a></p>
```

Xóa `[Read in Tiếng Việt](README.vn.md)` và `[Đọc bằng English](README.md)` ở cuối file tương ứng.

- [ ] **Step 3: Thêm đúng bốn badge dưới title ở cả hai file**

```html
<p align="center">
  <a href="https://github.com/HKStudio011/ReTran/actions/workflows/ci.yml"><img src="https://github.com/HKStudio011/ReTran/actions/workflows/ci.yml/badge.svg" alt="CI passing" /></a>
  <a href="https://github.com/HKStudio011/ReTran/releases/latest"><img src="https://img.shields.io/github/v/release/HKStudio011/ReTran" alt="Latest release" /></a>
  <a href="LICENSE.txt"><img src="https://img.shields.io/badge/license-Apache%202.0-blue.svg" alt="License Apache 2.0" /></a>
  <img src="https://img.shields.io/badge/.NET-10-purple.svg" alt=".NET 10" />
</p>
```

Không thêm badge nào khác hoặc thay đổi nội dung phần sau.

- [ ] **Step 4: Validate GREEN và render preview**

Run lại script render/assert HTML: PASS mọi navigation/badge/link checks. Mở HTML tạm và rà navigation, bốn badge, logo và nội dung còn lại. Không cài tool mới hoặc chạy lại .NET suite sau khi chỉ sửa Markdown.

- [ ] **Step 5: Review diff và commit**

Kiểm tra chỉ có bốn file được phép thay đổi. Commit:

```bash
git add README.md README.vn.md Docs/superpowers/specs/2026-11-28-readme-language-and-badges-design.md Docs/superpowers/plans/2026-11-28-readme-language-and-badges.md
git commit -m "docs: improve README language links and badges"
```

Giữ branch và không tự merge/push.
