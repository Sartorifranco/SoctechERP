import 'package:shared_preferences/shared_preferences.dart';

/// Headers para endpoints protegidos con [Authorize]: agrega el JWT guardado en el login.
Future<Map<String, String>> authHeaders({bool json = false}) async {
  final prefs = await SharedPreferences.getInstance();
  final token = prefs.getString('jwt_token');
  return {
    if (json) 'Content-Type': 'application/json',
    if (token != null) 'Authorization': 'Bearer $token',
  };
}
