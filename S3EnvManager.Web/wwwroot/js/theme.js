// 밝은/어두운 테마 선택과 본문 바로가기. 첫 화면이 잘못된 색으로 깜빡이지 않도록 <head>에서 바로 실행한다.
(() => {
	const storageKey = 's3envmanager-theme';
	const root = document.documentElement;
	const systemDark = window.matchMedia('(prefers-color-scheme: dark)');

	// 저장소를 막아 둔 브라우저에서는 선택을 기억하지 못할 뿐, 전환 자체는 이 변수로 동작한다.
	let chosen = null;
	try {
		chosen = localStorage.getItem(storageKey);
	} catch {
	}

	function apply() {
		const system = systemDark.matches ? 'dark' : 'light';
		const theme = chosen === 'dark' || chosen === 'light' ? chosen : system;
		if (root.dataset.theme !== theme) {
			root.dataset.theme = theme;
		}
	}

	apply();
	systemDark.addEventListener('change', apply);

	// Blazor의 enhanced navigation은 서버가 보낸 <html>에 맞추면서 data-theme를 지운다.
	new MutationObserver(apply).observe(root, { attributes: true, attributeFilter: ['data-theme'] });

	window.addEventListener('storage', event => {
		if (event.key === storageKey) {
			chosen = event.newValue;
			apply();
		}
	});

	document.addEventListener('click', event => {
		const toggle = event.target.closest?.('[data-set-theme]');
		if (toggle) {
			chosen = toggle.dataset.setTheme;
			try {
				localStorage.setItem(storageKey, chosen);
			} catch {
			}
			apply();
			// 누른 버튼은 숨겨지므로 대신 나타난 버튼으로 포커스를 옮긴다.
			toggle.parentElement
				.querySelector(`[data-set-theme]:not([data-set-theme="${chosen}"])`)?.focus();
			return;
		}

		// <base href="/"> 때문에 "#main-content"만으로는 첫 화면으로 이동하므로 직접 옮긴다.
		if (event.target.closest?.('.skip-link')) {
			event.preventDefault();
			document.getElementById('main-content')?.focus();
		}
	});
})();
