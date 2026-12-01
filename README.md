# cli

## CodexDesk 계정

창 오른쪽 위의 **C**를 누르면 로그인 페이지가 열립니다. **Google로 계속하기**, **이메일로 계속하기**, **새 계정 만들기** 중 하나를 선택하세요. 이메일 계정은 현재 Windows 사용자에게 저장됩니다. 로그인을 마치거나 **작업 공간으로**를 누르면 이전 화면으로 돌아갑니다. 로그인 후에는 오른쪽 위 이니셜을 눌러 이메일을 확인하거나 로그아웃할 수 있습니다.

### Google 로그인 설정

1. Google Cloud에서 OAuth 동의 화면을 구성하고 **데스크톱 앱** 유형의 OAuth 클라이언트를 만듭니다. 프로젝트가 테스트 상태라면 사용할 Google 계정을 테스트 사용자로 추가합니다. [Google 데스크톱 OAuth 설정](https://developers.google.com/identity/protocols/oauth2/native-app)
2. Windows 사용자 환경 변수 `CODEXDESK_GOOGLE_CLIENT_ID`에 클라이언트 ID를 입력합니다. 데스크톱 자격 증명에 `client_secret`이 함께 발급되었다면 `CODEXDESK_GOOGLE_CLIENT_SECRET`에 입력합니다.
3. 새 환경 변수가 적용되도록 앱을 다시 실행합니다. IDE에서 실행 중이면 IDE도 다시 시작합니다. **Google로 계속하기**를 누르면 기본 브라우저의 계정 선택 화면이 열립니다. 인증 후 CodexDesk로 돌아오면 오른쪽 위에 계정 이니셜이 표시됩니다.
