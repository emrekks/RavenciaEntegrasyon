import { useEffect } from 'react'
import { useToastStack } from '../shared/components/toast-stack-context'
import { subscribeNativeFailures } from '../shared/native-windows'

/** In the iOS app a link to a document is followed outside any screen (installNativeLinkHandling); its failure shows here. */
export function NativeFailureToast() {
  const stack = useToastStack()
  useEffect(() => subscribeNativeFailures(message => stack.show({ kind: 'error', message, key: 'native-failure' })), [stack])
  return null
}
