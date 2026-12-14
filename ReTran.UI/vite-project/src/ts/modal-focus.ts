const focusableSelector = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[tabindex]:not([tabindex="-1"])',
].join(',');

type FocusSession = {
  container: HTMLElement;
  trigger: HTMLElement | null;
  onKeyDown: (event: KeyboardEvent) => void;
};

const sessions = new Map<string, FocusSession>();

function focusableElements(container: HTMLElement): HTMLElement[] {
  return Array.from(container.querySelectorAll<HTMLElement>(focusableSelector))
    .filter(element => element.getClientRects().length > 0 &&
      element.getAttribute('aria-hidden') !== 'true');
}

function removeSession(ownerId: string, restore: boolean): void {
  const session = sessions.get(ownerId);
  if (!session) return;
  session.container.removeEventListener('keydown', session.onKeyDown);
  sessions.delete(ownerId);
  if (restore && sessions.size === 0 && session.trigger?.isConnected) {
    session.trigger.focus({ preventScroll: true });
  }
}

/**
 * Traps Tab navigation inside a modal and records its connected trigger.
 * Reinitializing the same owner preserves the original trigger; releasing it removes only that owner's listener.
 * Giữ Tab trong modal và ghi nhận trigger còn kết nối; khởi tạo lại cùng owner giữ trigger ban đầu.
 *
 * @param container Modal element that owns the keydown listener and initial focus.
 * @param ownerId Unique modal-owner identity used to release exactly this focus session.
 */
export function trapFocus(container: HTMLElement, ownerId: string): void {
  const previousTrigger = sessions.get(ownerId)?.trigger;
  const hadSession = sessions.has(ownerId);
  removeSession(ownerId, false);
  const trigger = hadSession
    ? previousTrigger ?? null
    : document.activeElement instanceof HTMLElement
      ? document.activeElement
      : null;
  const onKeyDown = (event: KeyboardEvent): void => {
    if (event.key !== 'Tab') return;
    const focusable = focusableElements(container);
    if (focusable.length === 0) {
      event.preventDefault();
      container.focus({ preventScroll: true });
      return;
    }

    const first = focusable[0]!;
    const last = focusable[focusable.length - 1]!;
    const active = document.activeElement;
    const outside = !(active instanceof Node) || !container.contains(active);
    const target = event.shiftKey
      ? outside || active === first ? last : null
      : outside || active === last ? first : null;
    if (!target) return;
    event.preventDefault();
    target.focus({ preventScroll: true });
  };

  sessions.set(ownerId, { container, trigger, onKeyDown });
  container.addEventListener('keydown', onKeyDown);
  const initial = container.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]')
    ?? focusableElements(container)[0]
    ?? container;
  initial.focus({ preventScroll: true });
}

/**
 * Releases an owned trap and restores its connected trigger only when no other trap remains active.
 * Unknown or already released owners are no-ops.
 * Giải phóng trap theo owner và chỉ khôi phục trigger còn kết nối khi không còn trap nào khác.
 *
 * @param ownerId Unique modal-owner identity passed to trapFocus.
 */
export function releaseFocus(ownerId: string): void {
  removeSession(ownerId, true);
}
