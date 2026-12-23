// window의 popstate 리스너는 등록한 순서대로 불린다. 저장하지 않은 변경을 지키려면 Blazor의 enhanced
// navigation보다 먼저 받아야 하므로, 이 파일은 blazor.web.js보다 앞에서 로드한다.
// 실제 판단은 필요한 화면이 window.popStateGuard에 넣어 둔 함수가 한다(EditSecrets.razor.js).
window.addEventListener('popstate', event => window.popStateGuard?.(event));
