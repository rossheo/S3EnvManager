const leaveMessage =
	'저장하지 않은 변경 사항이 있습니다. 이동하면 변경 내용이 사라집니다. 계속 이동하시겠습니까?';

let guardedUrl = null;
let guardedState = null;

function beforeUnloadHandler(event) {
	event.preventDefault();
	event.returnValue = '';
}

// 라우터가 정적으로 렌더되는 이 앱에서 메뉴 클릭은 blazor.web.js의 enhanced navigation(fetch 후 DOM 교체)으로
// 처리되어 beforeunload도, NavigationManager의 LocationChanging 핸들러도 불리지 않는다 - 그보다 먼저
// 클릭을 가로채 확인한다.
function linkClickHandler(event) {
	if (event.defaultPrevented || event.button !== 0 ||
		event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
		return;
	}

	const anchor = event.target.closest?.('a[href]');
	if (!anchor || (anchor.target && anchor.target !== '_self') || anchor.hasAttribute('download')) {
		return;
	}

	// 다른 사이트로 가는 링크는 페이지가 실제로 내려가므로 beforeunload가 맡는다.
	const url = new URL(anchor.href);
	const staysOnPage = url.pathname === location.pathname && url.search === location.search && url.hash;
	if (url.origin !== location.origin || staysOnPage) {
		return;
	}

	if (window.confirm(leaveMessage)) {
		unregisterLeaveGuard();
	} else {
		event.preventDefault();
		event.stopPropagation();
	}
}

// 뒤로/앞으로 가기도 enhanced navigation이 처리한다. popstate는 취소할 수 없고 이 시점에는 주소가 이미
// 바뀌어 있으므로, 취소하면 Blazor의 popstate 핸들러를 막고 편집 화면 주소를 되돌려 놓는다.
function popStateHandler(event) {
	const guarded = new URL(guardedUrl);
	if (location.pathname === guarded.pathname && location.search === guarded.search) {
		return;
	}

	if (window.confirm(leaveMessage)) {
		unregisterLeaveGuard();
	} else {
		event.stopImmediatePropagation();
		history.pushState(guardedState, '', guardedUrl);
	}
}

export function registerLeaveGuard() {
	guardedUrl = location.href;
	guardedState = history.state;
	window.addEventListener('beforeunload', beforeUnloadHandler);
	document.addEventListener('click', linkClickHandler, true);
	window.popStateGuard = popStateHandler;
}

export function unregisterLeaveGuard() {
	window.removeEventListener('beforeunload', beforeUnloadHandler);
	document.removeEventListener('click', linkClickHandler, true);
	window.popStateGuard = null;
}
