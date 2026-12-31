/* Chỉ bản Windows: thư viện không liên kết với CRT nào nên tự có ba hàm bộ nhớ và hàm dò ngăn xếp mà trình dịch gọi, cùng ký hiệu đánh dấu "có dùng số thực". */
#if defined(_WIN32)
#include <stddef.h>
#include <stdint.h>

int _fltused = 0;

/* Khung ngăn xếp lớn hơn một trang: Windows chỉ cấp thêm trang khi trang canh ngay dưới nó bị chạm tới, nên phải chạm lần lượt từng trang.
 * rax = cỡ khung; chỉ r10 và r11 được đổi. */
__asm__(
    ".globl __chkstk\n"
    "__chkstk:\n"
    "  leaq 8(%rsp), %r10\n"
    "  movq %r10, %r11\n"
    "  subq %rax, %r11\n"
    "1:\n"
    "  subq $4096, %r10\n"
    "  cmpq %r11, %r10\n"
    "  jb 2f\n"
    "  testb $0, (%r10)\n"
    "  jmp 1b\n"
    "2:\n"
    "  testb $0, (%r11)\n"
    "  retq\n");

/* rep movsb/stosb: vi xử lý x64 hiện nay chép theo khối 32–64 byte với lệnh này; đoạn rất ngắn thì chép tay. */
void *memcpy(void *to, const void *from, size_t size)
{
    void *start = to;
    if (size < 32) { uint8_t *d = to; const uint8_t *s = from; while (size--) { *d++ = *s++; __asm__ volatile("" ::: "memory"); } return start; }
    __asm__ volatile("rep movsb" : "+D"(to), "+S"(from), "+c"(size) :: "memory");
    return start;
}

void *memset(void *to, int value, size_t size)
{
    void *start = to;
    __asm__ volatile("rep stosb" : "+D"(to), "+c"(size) : "a"(value) : "memory");
    return start;
}

int memcmp(const void *a, const void *b, size_t size)
{
    const uint8_t *x = a, *y = b;
    for (; size >= 8; size -= 8, x += 8, y += 8)
    {
        uint64_t v, w;
        __builtin_memcpy(&v, x, 8);
        __builtin_memcpy(&w, y, 8);
        if (v != w) break;
    }
    for (; size; size--, x++, y++) if (*x != *y) return *x - *y;
    return 0;
}
#endif
