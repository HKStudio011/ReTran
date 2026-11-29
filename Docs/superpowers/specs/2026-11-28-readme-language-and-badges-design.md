# ReTran — điều hướng ngôn ngữ và badge README

Ngày: 2026-11-28
Trạng thái: Đã duyệt

## Mục đích

Làm phần đầu README rõ ràng và hữu ích hơn cho người mới mở trang GitHub: thấy ngay cả hai ngôn ngữ, trạng thái CI và giấy phép, mà không bị các badge không cần thiết làm nhiễu.

## Thiết kế đã chốt

- Đầu `README.md`: `English | Tiếng Việt`, English in đậm, Tiếng Việt liên kết sang `README.vn.md`.
- Đầu `README.vn.md`: `English | Tiếng Việt`, Tiếng Việt in đậm, English liên kết sang `README.md`.
- Bỏ `align="center"` khỏi dòng ngôn ngữ để căn trái; bỏ liên kết ngôn ngữ đơn lẻ cuối mỗi file.
- Thêm đủ bốn badge căn giữa dưới title ReTran, theo thứ tự: **CI passing**, **Release**, **License Apache 2.0**, **.NET 10**.
- CI badge trỏ workflow `.github/workflows/ci.yml`; Release trỏ bản phát hành mới nhất; license badge trỏ `LICENSE.txt`; .NET badge hiển thị `.NET 10`.
- Các nội dung còn lại giữ nguyên.

## Các hướng đã cân nhắc

- Bốn badge như `router-balancing`: là phương án user chốt cuối cùng.
- Hai badge Release + License hoặc CI + License: các phương án trung gian, được thay bằng bốn badge theo chốt cuối.
- Không badge: gọn nhất nhưng không đáp ứng yêu cầu hiển thị đủ thông tin của user.

## Kiểm chứng

- Cả hai file có navigation đủ hai ngôn ngữ, đúng link và đúng trạng thái in đậm.
- Có đủ bốn badge đúng URL và đúng thứ tự đã chốt.
- Render cả hai bằng `gh api markdown`, rà bố cục và liên kết; không cần chạy .NET test vì chỉ đổi Markdown.
- Commit `README.md`, `README.vn.md` cùng spec/plan của thay đổi; không tự merge/push nếu chưa có chỉ đạo tiếp theo.
