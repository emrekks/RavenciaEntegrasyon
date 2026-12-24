import { useEffect } from 'react'
import { useToastStack } from '../shared/components/toast-stack-context'
import { subscribeNativeFailures } from '../shared/native-windows'
import { takeSignOutFailure } from '../shared/sign-out'

export const signOutFailedMessage = 'Oturumunuz hâlâ açık. Bağlantınızı kontrol edip yeniden deneyin.'

/** Tells that the last Oturumu Kapat did not reach the server (the page came back signed in). In the iOS app a link to a document is followed outside any screen (installNativeLinkHandling); its failure shows here. */
export function NativeFailureToast() {
  const stack = useToastStack()
  useEffect(() => subscribeNativeFailures(message => stack.show({ kind: 'error', message, key: 'native-failure' })), [stack])
  useEffect(() => { if (takeSignOutFailure()) stack.show({ kind: 'error', title: 'Çıkış Yapılamadı', message: signOutFailedMessage, key: 'sign-out-failure' }) }, [stack])
  return null
}
