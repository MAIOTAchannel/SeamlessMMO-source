using System;
/// <summary>Rebind primary WASD controls while preserving alternative arrow controls.</summary>
public static class KeyboardMovementBindingPolicy
{
 public static bool IsPrimaryBinding(string partName, string originalPath)
 {
  string expected;
  switch(partName) {
   case "up": expected="<Keyboard>/w"; break;
   case "down": expected="<Keyboard>/s"; break;
   case "left": expected="<Keyboard>/a"; break;
   case "right": expected="<Keyboard>/d"; break;
   default: return false;
  }
  return string.Equals(originalPath,expected,StringComparison.OrdinalIgnoreCase);
 }
}
